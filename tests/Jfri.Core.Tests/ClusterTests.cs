using System.Net;
using System.Text.Json;
using Jfri.Core.Execution;
using Jfri.Core.Generation;
using Jfri.Core.Planning;
using Jfri.Core.Pricing;
using Jfri.Core.Providers;
using YamlDotNet.RepresentationModel;

namespace Jfri.Core.Tests;

/// <summary>Three servers behind the provider's load balancer: planning, manifests, scripts, the engine and the provider calls.</summary>
public sealed class ClusterTests
{
	const string Token = "Abcdefghijklmnopqrstuvwxyz0123456789ABCDEFGHIJKL";

	static DeploymentPlan Cluster(string fixture) => Planner.Plan(Fixtures.Analyze(fixture), new PlanOptions { Nodes = 3 }, fixture);

	static List<YamlMappingNode> Docs(string yaml)
	{
		var stream = new YamlStream();
		stream.Load(new StringReader(yaml));
		return stream.Documents.Select(d => (YamlMappingNode)d.RootNode).ToList();
	}

	static YamlNode At(YamlNode node, params object[] path)
	{
		foreach (var step in path)
		{
			node = step is int i ? ((YamlSequenceNode)node)[i] : ((YamlMappingNode)node)[(string)step];
		}
		return node;
	}

	static string Text(YamlNode node, params object[] path) => ((YamlScalarNode)At(node, path)).Value!;

	[Fact]
	public void A_cluster_plan_spreads_three_replicas_and_sizes_servers_to_cover_a_failed_one()
	{
		var plan = Cluster("laravel-mysql");
		var single = Fixtures.Plan("laravel-mysql");

		Assert.True(plan.IsCluster);
		Assert.Equal((3, 6), (plan.Web!.Replicas, plan.Web.MaxReplicas!.Value));
		Assert.Contains(plan.Decisions, d => d.Contains("Longhorn", StringComparison.Ordinal));
		Assert.Contains(plan.Decisions, d => d.Contains("load-balancer-ip", StringComparison.Ordinal));
		// Each server carries half the work (two servers must hold everything while one is down), plus etcd, Longhorn and cert-manager.
		var requests = plan.Processes.Sum(p => p.Resources.MemoryRequest * (p.MaxReplicas ?? p.Replicas)) + plan.Services.Sum(s => s.Resources.MemoryRequest);
		Assert.Equal(requests / 2 + 1800 + 350, plan.Resources.MinimumMemoryMb);
		Assert.True(plan.Resources.MemoryMb >= 4096);
		Assert.Equal(single.Resources.DiskGb, plan.Resources.DiskGb);

		// A SQLite file can't be shared between servers, and Compose is one server.
		var sqlite = Planner.Plan(Fixtures.Analyze("laravel-sqlite"), new PlanOptions { Nodes = 3 }, "notes");
		Assert.Equal(1, sqlite.Nodes);
		Assert.Contains(sqlite.Warnings, w => w.Contains("SQLite", StringComparison.Ordinal));
		Assert.Equal(1, Planner.Plan(Fixtures.Analyze("laravel-mysql"), new PlanOptions { Nodes = 3, Runtime = RuntimeKind.Compose }, "shop").Nodes);
	}

	[Fact]
	public void Cluster_manifests_replicate_storage_spread_web_and_let_every_server_serve_https()
	{
		var plan = Cluster("laravel-mysql");
		var files = KubernetesGenerator.Generate(plan, new RenderContext("shop.example.com", "rev1", SecretGenerator.Fill(plan.Secrets, null))).ToDictionary(f => f.Path, f => f.Content);

		var db = Docs(files["k8s/20-services.yaml"]).Single(d => Text(d, "kind") == "StatefulSet" && Text(d, "metadata", "name") == "db");
		Assert.Equal("longhorn", Text(db, "spec", "volumeClaimTemplates", 0, "spec", "storageClassName"));
		Assert.Equal("30", Text(db, "spec", "template", "spec", "tolerations", 0, "tolerationSeconds"));
		var storage = Docs(files["k8s/25-volumes.yaml"]).Single();
		Assert.Equal(("longhorn", "ReadWriteMany"), (Text(storage, "spec", "storageClassName"), Text(storage, "spec", "accessModes", 0)));
		Assert.Equal("longhorn", Text(Docs(files["k8s/60-backups.yaml"]).First(d => Text(d, "kind") == "PersistentVolumeClaim"), "spec", "storageClassName"));

		var app = Docs(files["k8s/40-app.yaml"]);
		var web = At(app.Single(d => Text(d, "kind") == "Deployment" && Text(d, "metadata", "name") == "web"), "spec", "template", "spec");
		Assert.Equal("kubernetes.io/hostname", Text(web, "topologySpreadConstraints", 0, "topologyKey"));
		Assert.Equal("node.kubernetes.io/unreachable", Text(web, "tolerations", 0, "key"));
		var worker = (YamlMappingNode)At(app.Single(d => Text(d, "kind") == "Deployment" && Text(d, "metadata", "name") == "worker"), "spec", "template", "spec");
		Assert.False(worker.Children.ContainsKey("topologySpreadConstraints"));
		Assert.True(worker.Children.ContainsKey("tolerations"));

		var ingress = Docs(files["k8s/50-ingress.yaml"]).Single(d => Text(d, "kind") == "Ingress");
		Assert.Equal("letsencrypt", Text(ingress, "metadata", "annotations", "cert-manager.io/cluster-issuer"));
		Assert.Equal(("shop.example.com", "web-tls"), (Text(ingress, "spec", "tls", 0, "hosts", 0), Text(ingress, "spec", "tls", 0, "secretName")));
		Assert.DoesNotContain("certresolver", files["k8s/50-ingress.yaml"]);
		Assert.Equal("ClusterIssuer", Text(Docs(files["k8s/05-cluster-issuer.yaml"]).Single(), "kind"));
		Assert.Contains(Docs(files["k8s/70-network-policy.yaml"]), d => Text(d, "metadata", "name") == "acme-solver-from-ingress");

		// The issuer and storage exist before anything that needs them.
		var deploy = files["k8s/deploy.sh"];
		Assert.True(deploy.IndexOf("rollout status deployment/longhorn-driver-deployer", StringComparison.Ordinal) < deploy.IndexOf("kubectl apply -f 25-volumes.yaml", StringComparison.Ordinal));
		Assert.True(deploy.IndexOf("kubectl apply -f 05-cluster-issuer.yaml", StringComparison.Ordinal) < deploy.IndexOf("50-ingress.yaml", StringComparison.Ordinal));

		// A single server is untouched: k3s' local storage and Traefik's own certificates.
		var one = Fixtures.Plan("laravel-mysql");
		var single = string.Concat(KubernetesGenerator.Generate(one, new RenderContext("shop.example.com", "rev1", SecretGenerator.Fill(one.Secrets, null))).Select(f => f.Content));
		Assert.DoesNotContain("longhorn", single);
		Assert.DoesNotContain("cert-manager", single);
		Assert.DoesNotContain("tolerations", single);
	}

	[Fact]
	public void The_first_server_starts_the_cluster_and_the_others_join_it()
	{
		var first = ServerScripts.ClusterBootstrap(new("203.0.113.1", "203.0.113.1", ["203.0.113.2", "203.0.113.3"]), Token, 2222);
		var join = ServerScripts.ClusterBootstrap(new("203.0.113.2", "203.0.113.1", ["203.0.113.1", "203.0.113.3"]), Token);

		Assert.Contains("server --cluster-init --node-ip 203.0.113.1", first);
		Assert.Contains("server --server https://203.0.113.1:6443 --node-ip 203.0.113.2", join);
		foreach (var script in new[] { first, join })
		{
			Assert.Contains("--flannel-backend wireguard-native --embedded-registry --secrets-encryption", script);
			Assert.Contains("/etc/rancher/k3s/registries.yaml", script);
			Assert.Contains("open-iscsi nfs-common", script);
			Assert.Contains("ufw allow 80/tcp", script);
		}
		Assert.Contains("ufw allow from 203.0.113.2", first);
		Assert.Contains("ufw allow from 203.0.113.3", first);
		Assert.Contains("ufw allow 2222/tcp", first);
		Assert.Contains("ufw allow from 203.0.113.1", join);
		// Only the first server builds images and installs the add-ons.
		Assert.Contains("Installing Docker", first);
		Assert.Contains("jfri-cluster.yaml", first);
		Assert.DoesNotContain("Installing Docker", join);
		Assert.DoesNotContain("jfri-cluster.yaml", join);

		Assert.Throws<ArgumentException>(() => ServerScripts.ClusterBootstrap(new("203.0.113.1", "203.0.113.1", []), "short"));
		Assert.Throws<ArgumentException>(() => ServerScripts.ClusterBootstrap(new("203.0.113.1", "203.0.113.1", ["203.0.113.2; rm -rf /"]), Token));

		var addons = Docs(KubernetesGenerator.ClusterAddons());
		Assert.Equal(["longhorn", "cert-manager", "traefik"], addons.Select(d => Text(d, "metadata", "name")));
		Assert.Contains("defaultClass: false", Text(addons[0], "spec", "valuesContent"));
		Assert.Contains("replicas: 2", Text(addons[2], "spec", "valuesContent"));
	}

	[Fact]
	public async Task The_engine_forms_the_cluster_and_checks_the_app_through_the_load_balancer()
	{
		var plan = Cluster("laravel-mysql");
		var secrets = SecretGenerator.Fill(plan.Secrets, null);
		var (first, second, third) = (new FakeRemoteHost(), new FakeRemoteHost(), new FakeRemoteHost());
		var log = new List<string>();
		var request = new DeploymentRequest
		{
			Plan = plan,
			Revision = "abc123-20261207t101500",
			Secrets = secrets,
			Host = "laravel-mysql.198-51-100-7.sslip.io",
			WriteSource = (stream, ct) => stream.WriteAsync("fake tarball"u8.ToArray(), ct).AsTask(),
			Cluster = new ClusterSetup { FirstIp = "203.0.113.1", Token = Token, Members = [new(second, "203.0.113.2"), new(third, "203.0.113.3")] },
			VerifyAddress = "198.51.100.7",
		};

		await new DeploymentEngine().DeployAsync(request, first, log.Add, CancellationToken.None);

		Assert.Contains("--cluster-init", first.Scripts[0]);
		Assert.Contains("--server https://203.0.113.1:6443 --node-ip 203.0.113.2", Assert.Single(second.Scripts));
		Assert.Contains("--server https://203.0.113.1:6443 --node-ip 203.0.113.3", Assert.Single(third.Scripts));
		// Everything else (upload, build, release) happens on the first server only.
		Assert.Empty(second.Files);
		Assert.Contains("--resolve 'laravel-mysql.198-51-100-7.sslip.io:443:198.51.100.7'", first.Scripts[^1]);
		Assert.Contains(log, l => l.StartsWith("Server 3 of 3 (203.0.113.3): joining", StringComparison.Ordinal));
		Assert.All(log, l => Assert.DoesNotContain(Token, l));

		// A cluster needs a cluster plan.
		var single = Fixtures.Plan("laravel-mysql");
		await Assert.ThrowsAsync<ArgumentException>(() => new DeploymentEngine().DeployAsync(new DeploymentRequest
		{
			Plan = single,
			Revision = request.Revision,
			Secrets = SecretGenerator.Fill(single.Secrets, null),
			Host = request.Host,
			WriteSource = request.WriteSource,
			Cluster = request.Cluster,
		}, new FakeRemoteHost(), _ => { }, CancellationToken.None));
	}

	[Fact]
	public async Task DigitalOcean_and_Hetzner_load_balancers_forward_tcp_80_and_443_to_every_server()
	{
		var digitalOcean = new FakeHttpHandler((request, _) => request.Method == HttpMethod.Post
			? (HttpStatusCode.Accepted, """{"load_balancer":{"id":"lb-9","ip":"","status":"new"}}""")
			: (HttpStatusCode.OK, """{"load_balancer":{"id":"lb-9","ip":"198.51.100.7","status":"active"}}"""));
		var doProvider = new DigitalOceanProvider(new HttpClient(digitalOcean));
		var pending = await doProvider.CreateLoadBalancerAsync("tok", "jfri-shop-abc-lb", "nyc3", ["11", "12", "13"], CancellationToken.None);
		Assert.Equal(("lb-9", null, false), (pending.Id, pending.Ipv4, pending.Ready));
		Assert.Equal(new ProvisionedLoadBalancer("lb-9", "198.51.100.7", true), await doProvider.GetLoadBalancerAsync("tok", "lb-9", CancellationToken.None));
		Assert.Equal("https://api.digitalocean.com/v2/load_balancers", digitalOcean.Requests[0].Url);
		using (var body = JsonDocument.Parse(digitalOcean.Requests[0].Body!))
		{
			var root = body.RootElement;
			Assert.Equal([11L, 12L, 13L], root.GetProperty("droplet_ids").EnumerateArray().Select(e => e.GetInt64()));
			Assert.Equal([80, 443], root.GetProperty("forwarding_rules").EnumerateArray().Select(r => r.GetProperty("entry_port").GetInt32()));
			Assert.All(root.GetProperty("forwarding_rules").EnumerateArray(), r => Assert.Equal("tcp", r.GetProperty("target_protocol").GetString()));
			Assert.Equal("tcp", root.GetProperty("health_check").GetProperty("protocol").GetString());
		}

		var hetzner = new FakeHttpHandler((_, _) => (HttpStatusCode.Created, """{"load_balancer":{"id":5,"public_net":{"ipv4":{"ip":"198.51.100.8"}}},"action":{"id":1}}"""));
		var lb = await new HetznerProvider(new HttpClient(hetzner)).CreateLoadBalancerAsync("tok", "jfri-shop-abc-lb", "nbg1", ["7", "8", "9"], CancellationToken.None);
		Assert.Equal(new ProvisionedLoadBalancer("5", "198.51.100.8", true), lb);
		using (var body = JsonDocument.Parse(hetzner.Requests.Single().Body!))
		{
			var root = body.RootElement;
			Assert.Equal(("lb11", "nbg1"), (root.GetProperty("load_balancer_type").GetString(), root.GetProperty("location").GetString()));
			Assert.Equal([7L, 8L, 9L], root.GetProperty("targets").EnumerateArray().Select(t => t.GetProperty("server").GetProperty("id").GetInt64()));
			Assert.Equal([80, 443], root.GetProperty("services").EnumerateArray().Select(s => s.GetProperty("listen_port").GetInt32()));
		}
	}

	[Fact]
	public void A_cluster_costs_three_servers_and_a_load_balancer_where_jfri_can_build_one()
	{
		var need = new ResourceEstimate(2, 3500, 50, 2500);
		var quote = CostEstimator.Quote(need, providerBackups: false, needsX86: false, ProviderCatalog.Fallback(ProviderCatalog.DigitalOcean), nodes: 3)!;
		var single = CostEstimator.Quote(need, false, false, ProviderCatalog.Fallback(ProviderCatalog.DigitalOcean))!;

		Assert.Equal(single.Server.Id, quote.Server.Id);
		Assert.Equal(single.Total * 3 + 12m, quote.Total);
		Assert.StartsWith("3 × ", quote.Lines[0].Label);
		Assert.Contains(quote.Lines, l => l.Label.Contains("load balancer", StringComparison.Ordinal));
		Assert.Null(CostEstimator.Quote(need, false, false, ProviderCatalog.Fallback(ProviderCatalog.Vultr), nodes: 3));
	}
}
