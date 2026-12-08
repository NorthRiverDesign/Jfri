using System.Text;
using Jfri.Core.Planning;

namespace Jfri.Core.Generation;

/// <summary>Shell scripts Jfri runs on a server over SSH. Every script is idempotent: re-running it converges, never duplicates.</summary>
public static class ServerScripts
{
	public const string Root = "/opt/jfri";
	public const int BootstrapVersion = 1;

	public static string AppDir(string appName) => $"{Root}/apps/{appName}";

	/// <summary>
	/// Hardens a fresh Ubuntu/Debian server and installs the runtime: firewall (SSH, HTTP, HTTPS
	/// only), unattended security upgrades, fail2ban, swap on small machines, Docker with BuildKit,
	/// and for Kubernetes, k3s with secrets encrypted at rest plus Traefik configured for Let's Encrypt.
	/// </summary>
	public static string Bootstrap(RuntimeKind runtime, string? acmeEmail, int sshPort = 22)
	{
		if (sshPort is < 1 or > 65535)
		{
			throw new ArgumentOutOfRangeException(nameof(sshPort));
		}
		var marker = $"/etc/jfri/bootstrap-{runtime.ToString().ToLowerInvariant()}-v{BootstrapVersion}";
		var sb = new StringBuilder();
		sb.AppendLine("#!/usr/bin/env bash");
		sb.AppendLine("set -euo pipefail");
		sb.AppendLine("export DEBIAN_FRONTEND=noninteractive");
		sb.AppendLine($"if [ -f {marker} ]; then echo 'Server already prepared.'; exit 0; fi");
		Harden(sb, sshPort, runtime == RuntimeKind.Kubernetes, "", []);
		InstallDocker(sb, compose: runtime == RuntimeKind.Compose);
		if (runtime == RuntimeKind.Kubernetes)
		{
			sb.AppendLine("echo '==> Installing k3s'");
			sb.AppendLine("if ! command -v k3s >/dev/null; then");
			sb.AppendLine("  curl -sfL https://get.k3s.io | $SUDO env INSTALL_K3S_CHANNEL=stable INSTALL_K3S_EXEC='server --write-kubeconfig-mode 600 --secrets-encryption' sh -");
			sb.AppendLine("fi");
			sb.AppendLine("$SUDO mkdir -p /var/lib/rancher/k3s/server/manifests");
			sb.AppendLine("$SUDO tee /var/lib/rancher/k3s/server/manifests/jfri-traefik.yaml >/dev/null <<'JFRI_EOF'");
			sb.Append(KubernetesGenerator.TraefikConfig(acmeEmail));
			sb.AppendLine("JFRI_EOF");
			sb.AppendLine("echo '==> Waiting for the cluster'");
			sb.AppendLine("for i in $(seq 1 60); do $SUDO k3s kubectl get nodes 2>/dev/null | grep ' Ready' >/dev/null && break; sleep 5; done");
			sb.AppendLine("$SUDO k3s kubectl get nodes");
		}
		sb.AppendLine($"$SUDO mkdir -p /etc/jfri {Root}/apps /var/lib/jfri/backups");
		sb.AppendLine($"$SUDO chmod 700 {Root} /var/lib/jfri");
		sb.AppendLine($"$SUDO touch {marker}");
		sb.AppendLine("echo 'Server ready.'");
		return sb.ToString();
	}

	/// <summary>
	/// The hardening every server gets: base packages, automatic security updates, fail2ban, a firewall
	/// allowing only SSH, HTTP and HTTPS (plus the other servers of a cluster), and swap on small machines.
	/// </summary>
	static void Harden(StringBuilder sb, int sshPort, bool kubernetes, string extraPackages, IReadOnlyList<string> peers)
	{
		sb.AppendLine("if [ \"$(id -u)\" -ne 0 ]; then SUDO=sudo; else SUDO=; fi");
		sb.AppendLine("echo '==> Waiting for cloud-init and apt locks'");
		sb.AppendLine("command -v cloud-init >/dev/null && $SUDO cloud-init status --wait >/dev/null 2>&1 || true");
		sb.AppendLine("for i in $(seq 1 60); do $SUDO fuser /var/lib/dpkg/lock-frontend >/dev/null 2>&1 || break; sleep 5; done");
		sb.AppendLine("echo '==> Installing base packages'");
		sb.AppendLine("$SUDO apt-get update -qq");
		sb.AppendLine($"$SUDO apt-get install -y -qq ca-certificates curl ufw fail2ban unattended-upgrades{extraPackages} >/dev/null");
		sb.AppendLine("echo '==> Enabling automatic security updates'");
		sb.AppendLine("printf 'APT::Periodic::Update-Package-Lists \"1\";\\nAPT::Periodic::Unattended-Upgrade \"1\";\\n' | $SUDO tee /etc/apt/apt.conf.d/20auto-upgrades >/dev/null");
		sb.AppendLine("$SUDO systemctl enable --now fail2ban >/dev/null 2>&1 || true");
		sb.AppendLine($"echo '==> Configuring the firewall (SSH on {sshPort}, 80, 443 only)'");
		sb.AppendLine("$SUDO ufw default deny incoming >/dev/null");
		sb.AppendLine("$SUDO ufw default allow outgoing >/dev/null");
		sb.AppendLine($"$SUDO ufw allow {sshPort}/tcp >/dev/null");
		sb.AppendLine("$SUDO ufw allow 80/tcp >/dev/null");
		sb.AppendLine("$SUDO ufw allow 443/tcp >/dev/null");
		sb.AppendLine("$SUDO ufw allow 443/udp >/dev/null");
		if (kubernetes)
		{
			sb.AppendLine("# Pod and service networks must reach each other (k3s defaults).");
			sb.AppendLine("$SUDO ufw allow from 10.42.0.0/16 >/dev/null");
			sb.AppendLine("$SUDO ufw allow from 10.43.0.0/16 >/dev/null");
		}
		foreach (var peer in peers)
		{
			sb.AppendLine($"$SUDO ufw allow from {peer} >/dev/null");
		}
		sb.AppendLine("$SUDO ufw --force enable >/dev/null");
		sb.AppendLine("echo '==> Adding swap on small servers'");
		sb.AppendLine("if [ \"$(swapon --show | wc -l)\" -eq 0 ] && [ \"$(awk '/MemTotal/ {print $2}' /proc/meminfo)\" -lt 8000000 ]; then");
		sb.AppendLine("  $SUDO fallocate -l 2G /swapfile && $SUDO chmod 600 /swapfile && $SUDO mkswap /swapfile >/dev/null && $SUDO swapon /swapfile");
		sb.AppendLine("  echo '/swapfile none swap sw 0 0' | $SUDO tee -a /etc/fstab >/dev/null");
		sb.AppendLine("fi");
	}

	/// <summary>Docker with BuildKit (images are built on the server), with rotated logs.</summary>
	static void InstallDocker(StringBuilder sb, bool compose)
	{
		sb.AppendLine("echo '==> Installing Docker with BuildKit'");
		sb.AppendLine("if ! command -v docker >/dev/null; then");
		sb.AppendLine("  $SUDO apt-get install -y -qq docker.io >/dev/null");
		sb.AppendLine("fi");
		sb.AppendLine("$SUDO apt-get install -y -qq docker-buildx >/dev/null 2>&1 || $SUDO apt-get install -y -qq docker-buildx-plugin >/dev/null 2>&1 || true");
		if (compose)
		{
			sb.AppendLine("$SUDO apt-get install -y -qq docker-compose-v2 >/dev/null 2>&1 || $SUDO apt-get install -y -qq docker-compose-plugin >/dev/null 2>&1 || $SUDO apt-get install -y -qq docker-compose >/dev/null");
		}
		sb.AppendLine("$SUDO mkdir -p /etc/docker");
		sb.AppendLine("[ -f /etc/docker/daemon.json ] || echo '{\"log-driver\":\"json-file\",\"log-opts\":{\"max-size\":\"10m\",\"max-file\":\"5\"},\"live-restore\":true}' | $SUDO tee /etc/docker/daemon.json >/dev/null");
		sb.AppendLine("$SUDO systemctl enable docker >/dev/null 2>&1 && $SUDO systemctl restart docker");
	}

	/// <summary>A server's part in a cluster: its own address, the first server's, and every other server's (for the firewall).</summary>
	public sealed record ClusterNode(string Ip, string FirstIp, IReadOnlyList<string> PeerIps)
	{
		public bool First => Ip == FirstIp;
	}

	/// <summary>
	/// Prepares one server of a multi-server cluster: the same hardening as a single server, with the
	/// firewall also open to the other servers; k3s as a server (embedded etcd, so the control plane
	/// survives losing one), WireGuard between servers, the embedded registry mirror that shares images
	/// built on the first server, and Longhorn's prerequisites. The first server also gets Docker (it
	/// builds the images) and the cluster add-ons. Run it on the first server, then on the others one
	/// at a time.
	/// </summary>
	public static string ClusterBootstrap(ClusterNode node, string token, int sshPort = 22)
	{
		if (sshPort is < 1 or > 65535)
		{
			throw new ArgumentOutOfRangeException(nameof(sshPort));
		}
		if (!IsIpv4(node.Ip) || !IsIpv4(node.FirstIp) || !node.PeerIps.All(IsIpv4))
		{
			throw new ArgumentException("Cluster servers need IPv4 addresses.", nameof(node));
		}
		if (token.Length < 32 || !token.All(char.IsAsciiLetterOrDigit))
		{
			throw new ArgumentException("The cluster token must be 32+ letters and digits.", nameof(token));
		}
		var marker = $"/etc/jfri/bootstrap-cluster-v{BootstrapVersion}";
		var join = node.First ? "--cluster-init" : $"--server https://{node.FirstIp}:6443";
		var sb = new StringBuilder();
		sb.AppendLine("#!/usr/bin/env bash");
		sb.AppendLine("set -euo pipefail");
		sb.AppendLine("export DEBIAN_FRONTEND=noninteractive");
		sb.AppendLine($"if [ -f {marker} ]; then echo 'Server already in the cluster.'; exit 0; fi");
		Harden(sb, sshPort, kubernetes: true, " open-iscsi nfs-common", node.PeerIps);
		sb.AppendLine("# WireGuard between the servers (flannel wireguard-native).");
		sb.AppendLine("$SUDO ufw allow 51820/udp >/dev/null");
		sb.AppendLine("$SUDO systemctl enable --now iscsid >/dev/null 2>&1 || true");
		if (node.First)
		{
			InstallDocker(sb, compose: false);
		}
		sb.AppendLine("echo '==> Sharing images between the servers (k3s embedded registry mirror)'");
		sb.AppendLine("$SUDO mkdir -p /etc/rancher/k3s");
		sb.AppendLine("printf 'mirrors:\\n  docker.io:\\n' | $SUDO tee /etc/rancher/k3s/registries.yaml >/dev/null");
		sb.AppendLine($"echo '==> Installing k3s ({(node.First ? "first server of the cluster" : $"joining {node.FirstIp}")})'");
		sb.AppendLine($"token='{token}'");
		sb.AppendLine("if ! command -v k3s >/dev/null; then");
		sb.AppendLine($"  curl -sfL https://get.k3s.io | $SUDO env INSTALL_K3S_CHANNEL=stable K3S_TOKEN=\"$token\" INSTALL_K3S_EXEC='server {join} --node-ip {node.Ip} --tls-san {node.Ip} --flannel-backend wireguard-native --embedded-registry --secrets-encryption --write-kubeconfig-mode 600' sh -");
		sb.AppendLine("fi");
		if (node.First)
		{
			sb.AppendLine("$SUDO mkdir -p /var/lib/rancher/k3s/server/manifests");
			sb.AppendLine("$SUDO tee /var/lib/rancher/k3s/server/manifests/jfri-cluster.yaml >/dev/null <<'JFRI_EOF'");
			sb.Append(KubernetesGenerator.ClusterAddons());
			sb.AppendLine("JFRI_EOF");
		}
		sb.AppendLine("echo '==> Waiting for this server to be ready'");
		sb.AppendLine($"for i in $(seq 1 60); do $SUDO k3s kubectl get node \"$(hostname)\" 2>/dev/null | grep ' Ready' >/dev/null && break; sleep 5; done");
		sb.AppendLine("$SUDO k3s kubectl get nodes");
		sb.AppendLine($"$SUDO mkdir -p /etc/jfri {Root}/apps /var/lib/jfri/backups");
		sb.AppendLine($"$SUDO chmod 700 {Root} /var/lib/jfri");
		sb.AppendLine($"$SUDO touch {marker}");
		sb.AppendLine("echo 'Server ready.'");
		return sb.ToString();
	}

	static bool IsIpv4(string value) => System.Net.IPAddress.TryParse(value, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && value == ip.ToString();

	/// <summary>
	/// Unpacks the uploaded source, builds the image with BuildKit, makes it available to the runtime
	/// and runs the generated deploy script. Old builds and images are pruned (last 3 kept).
	/// </summary>
	public static string BuildAndDeploy(DeploymentPlan plan, string revision, string dockerfileRelative)
	{
		var app = AppDir(plan.AppName);
		var image = $"{plan.ImageRepository}:{revision}";
		var context = string.IsNullOrEmpty(plan.BuildContext) ? "." : plan.BuildContext;
		var runtimeDir = plan.Runtime == RuntimeKind.Kubernetes ? "k8s" : "compose";
		var sb = new StringBuilder();
		sb.AppendLine("#!/usr/bin/env bash");
		sb.AppendLine("set -euo pipefail");
		sb.AppendLine("if [ \"$(id -u)\" -ne 0 ]; then SUDO=sudo; else SUDO=; fi");
		sb.AppendLine($"app={app}");
		sb.AppendLine($"rev={revision}");
		sb.AppendLine("src=\"$app/builds/$rev\"");
		sb.AppendLine("echo '==> Unpacking source'");
		sb.AppendLine("rm -rf \"$src\" && mkdir -p \"$src\"");
		sb.AppendLine("tar -xzf \"$app/source.tar.gz\" -C \"$src\" --no-same-owner");
		sb.AppendLine("if [ -d \"$app/overlay\" ]; then cp -a \"$app/overlay/.\" \"$src/\"; fi");
		sb.AppendLine($"echo '==> Building {image}'");
		sb.AppendLine("cd \"$src\"");
		sb.AppendLine($"DOCKER_BUILDKIT=1 $SUDO docker build --pull -f {dockerfileRelative} -t {image} {context}");
		if (plan.Runtime == RuntimeKind.Kubernetes)
		{
			sb.AppendLine("echo '==> Loading the image into k3s'");
			sb.AppendLine($"$SUDO docker save {image} | $SUDO k3s ctr -n k8s.io images import - >/dev/null");
		}
		sb.AppendLine("echo '==> Deploying'");
		sb.AppendLine($"$SUDO env JFRI_REVISION=\"$rev\" bash \"$app/{runtimeDir}/deploy.sh\"");
		sb.AppendLine("echo '==> Cleaning up old builds'");
		sb.AppendLine("ls -1dt \"$app\"/builds/* 2>/dev/null | tail -n +4 | xargs -r rm -rf");
		sb.AppendLine($"$SUDO docker images {plan.ImageRepository} --format '{{{{.Tag}}}}' | tail -n +4 | xargs -r -I{{}} $SUDO docker rmi {plan.ImageRepository}:{{}} >/dev/null 2>&1 || true");
		sb.AppendLine("rm -f \"$app/source.tar.gz\"");
		return sb.ToString();
	}

	/// <summary>
	/// Makes sure an earlier build is still on the server before a rollback changes anything. Docker
	/// keeps the last three builds; k3s keeps its own copy until its image garbage collection runs.
	/// </summary>
	public static string CheckImage(DeploymentPlan plan, string revision)
	{
		var image = $"{plan.ImageRepository}:{revision}";
		var sb = new StringBuilder();
		sb.AppendLine("#!/usr/bin/env bash");
		sb.AppendLine("set -euo pipefail");
		sb.AppendLine("if [ \"$(id -u)\" -ne 0 ]; then SUDO=sudo; else SUDO=; fi");
		sb.AppendLine($"image={image}");
		sb.AppendLine("echo \"==> Looking for $image\"");
		if (plan.Runtime == RuntimeKind.Kubernetes)
		{
			// No grep -q: it exits at the first match, and pipefail would then fail on ctr's broken pipe.
			sb.AppendLine("if $SUDO k3s ctr -n k8s.io images ls -q | grep -Fx \"docker.io/$image\" >/dev/null; then echo 'Found it in k3s.'; exit 0; fi");
			sb.AppendLine("if $SUDO docker image inspect \"$image\" >/dev/null 2>&1; then");
			sb.AppendLine("  echo 'Loading it into k3s'");
			sb.AppendLine("  $SUDO docker save \"$image\" | $SUDO k3s ctr -n k8s.io images import - >/dev/null");
			sb.AppendLine("  exit 0");
			sb.AppendLine("fi");
		}
		else
		{
			sb.AppendLine("if $SUDO docker image inspect \"$image\" >/dev/null 2>&1; then echo 'Found it.'; exit 0; fi");
		}
		sb.AppendLine($"echo 'The build of {revision} is no longer on the server (Jfri keeps the last three). Deploy that commit again instead.' >&2");
		sb.AppendLine("exit 1");
		return sb.ToString();
	}

	/// <summary>Runs the uploaded deploy script for an image that's already on the server.</summary>
	public static string Release(DeploymentPlan plan, string revision)
	{
		var runtimeDir = plan.Runtime == RuntimeKind.Kubernetes ? "k8s" : "compose";
		return $"""
			#!/usr/bin/env bash
			set -euo pipefail
			if [ "$(id -u)" -ne 0 ]; then SUDO=sudo; else SUDO=; fi
			echo '==> Releasing {revision}'
			$SUDO env JFRI_REVISION={revision} bash {AppDir(plan.AppName)}/{runtimeDir}/deploy.sh

			""";
	}

	/// <summary>
	/// Removes an app from a server: its Kubernetes namespace or Compose project with the database and
	/// volumes, its images and its files. Backups are kept in /var/lib/jfri/backups/&lt;app&gt;; on
	/// Kubernetes they live in a volume inside the namespace, so they're copied out first, and nothing is
	/// deleted if that copy fails. Works whichever runtime the app used, and on half-deployed apps.
	/// </summary>
	public static string Teardown(string appName)
	{
		if (!Planner.IsValidSlug(appName))
		{
			throw new ArgumentException($"Invalid app name {appName}.", nameof(appName));
		}
		return $$"""
			#!/usr/bin/env bash
			set -euo pipefail
			if [ "$(id -u)" -ne 0 ]; then SUDO=sudo; else SUDO=; fi
			name={{appName}}
			app={{AppDir(appName)}}
			keep=/var/lib/jfri/backups/$name
			if command -v k3s >/dev/null 2>&1 && $SUDO k3s kubectl get namespace "$name" >/dev/null 2>&1; then
			  managed=$($SUDO k3s kubectl get namespace "$name" -o jsonpath='{.metadata.labels.app\.kubernetes\.io/managed-by}')
			  if [ "$managed" != "jfri" ]; then
			    echo "Namespace $name wasn't created by Jfri; leaving it alone." >&2
			    exit 1
			  fi
			  # Any error other than "no such volume claim" stops the script: the backups must not go with the namespace.
			  pv=$($SUDO k3s kubectl -n "$name" get pvc backups --ignore-not-found -o jsonpath='{.spec.volumeName}')
			  if [ -n "$pv" ]; then
			    path=$($SUDO k3s kubectl get pv "$pv" -o jsonpath='{.spec.local.path}{.spec.hostPath.path}')
			    driver=$($SUDO k3s kubectl get pv "$pv" -o jsonpath='{.spec.csi.driver}')
			    if [ "$driver" = driver.longhorn.io ]; then
			      # A cluster's volume lives in Longhorn, not in a directory: read it out through a pod.
			      echo "==> Keeping the backups in $keep"
			      printf '%s\n' 'apiVersion: v1' 'kind: Pod' 'metadata:' '  name: jfri-backup-export' 'spec:' '  restartPolicy: Never' '  containers:' '    - name: export' '      image: alpine:3' '      command: ["sleep", "900"]' '      volumeMounts:' '        - name: backups' '          mountPath: /backups' '          readOnly: true' '  volumes:' '    - name: backups' '      persistentVolumeClaim:' '        claimName: backups' \
			        | $SUDO k3s kubectl -n "$name" apply -f - >/dev/null
			      if ! $SUDO k3s kubectl -n "$name" wait --for=condition=Ready pod/jfri-backup-export --timeout=300s >/dev/null; then
			        echo "Couldn't read the backups volume ($pv), so nothing was deleted." >&2
			        exit 1
			      fi
			      $SUDO mkdir -p "$keep"
			      $SUDO k3s kubectl -n "$name" exec jfri-backup-export -- tar -C /backups -cf - . | $SUDO tar -C "$keep" -xf -
			    elif [ -z "$path" ] || ! $SUDO test -d "$path"; then
			      echo "Couldn't find the backups volume ($pv) on disk, so nothing was deleted." >&2
			      exit 1
			    else
			      echo "==> Keeping the backups in $keep"
			      $SUDO mkdir -p "$keep"
			      $SUDO cp -a "$path/." "$keep/"
			    fi
			  fi
			  echo "==> Deleting namespace $name (app, database, volumes)"
			  $SUDO k3s kubectl delete namespace "$name" --timeout=300s
			  $SUDO k3s ctr -n k8s.io images ls -q | grep -F "docker.io/jfri/$name:" | xargs -r $SUDO k3s ctr -n k8s.io images rm >/dev/null 2>&1 || true
			fi
			if command -v docker >/dev/null 2>&1; then
			  if [ -f "$app/compose/compose.yaml" ]; then
			    echo "==> Stopping the containers and deleting their volumes"
			    $SUDO docker compose -f "$app/compose/compose.yaml" down --volumes --remove-orphans --timeout 30
			  elif [ -n "$($SUDO docker ps -aq --filter "label=com.docker.compose.project=$name")" ]; then
			    echo "==> Stopping the containers and deleting their volumes"
			    $SUDO docker compose -p "$name" down --volumes --remove-orphans --timeout 30
			  fi
			  $SUDO docker volume ls -q --filter "label=com.docker.compose.project=$name" | xargs -r $SUDO docker volume rm >/dev/null
			  $SUDO docker images "jfri/$name" -q | sort -u | xargs -r $SUDO docker rmi -f >/dev/null 2>&1 || true
			fi
			echo "==> Deleting $app"
			$SUDO rm -rf "$app"
			if $SUDO test -d "$keep"; then echo "Backups are kept in $keep."; fi
			echo "Removed $name from this server."

			""";
	}

	/// <summary>
	/// Checks the app answers through the public proxy (from the server itself, with the right Host
	/// header). The proxy's own "404 page not found" means the route isn't live yet, so it doesn't count;
	/// with a health check path only 2xx/3xx do. Then checks the certificate is trusted: a missing
	/// Let's Encrypt certificate is a warning, because the app is up and the proxy keeps retrying.
	/// </summary>
	/// <param name="address">Where to send the request: the server itself, or a cluster's load balancer (so the check covers it too).</param>
	public static string Verify(DeploymentPlan plan, string host, string address = "127.0.0.1")
	{
		if (!System.Net.IPAddress.TryParse(address, out _))
		{
			throw new ArgumentException("Not an IP address.", nameof(address));
		}
		var path = plan.App.HealthCheckPath ?? "/";
		var below = plan.App.HealthCheckPath is null ? 500 : 400;
		return $$"""
			#!/usr/bin/env bash
			set -uo pipefail
			url='https://{{host}}{{path}}'
			body=$(mktemp)
			trap 'rm -f "$body"' EXIT
			code=000
			for i in $(seq 1 36); do
			  code=$(curl -sk --max-time 10 -o "$body" -w '%{http_code}' --resolve '{{host}}:443:{{address}}' "$url") || code=000
			  if [ "$code" = 404 ] && [ "$(head -c 100 "$body")" = '404 page not found' ]; then code=000; fi
			  if [ "$code" -ge 200 ] && [ "$code" -lt {{below}} ]; then
			    echo "HTTP $code from $url"
			    for j in $(seq 1 12); do
			      if curl -s --max-time 10 -o /dev/null --resolve '{{host}}:443:{{address}}' "$url"; then echo 'The HTTPS certificate is trusted.'; exit 0; fi
			      sleep 5
			    done
			    echo "Warning: the app answers, but its HTTPS certificate isn't trusted yet. Let's Encrypt needs ports 80 and 443 open to the internet{{(plan.Domain is null ? "" : $" and the DNS A record of {host} pointing at this server")}}; the proxy keeps retrying." >&2
			    exit 0
			  fi
			  sleep 5
			done
			echo "The app didn't answer through the proxy (last status: $code)." >&2
			exit 1

			""";
	}
}
