using System.Security.Cryptography;
using Jfri.Core.Execution;
using Jfri.Core.Planning;
using Jfri.Core.Providers;
using Jfri.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Jfri.Web.Services;

/// <summary>
/// Buys servers through a provider's API: one, or a cluster (several servers plus the provider's load
/// balancer in front of them). Every server and the load balancer are recorded before and as soon as
/// they exist, so nothing that's billing is ever lost track of, even when a later step fails.
/// </summary>
public static class ServerProvisioner
{
	const string TokenAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";

	/// <summary>Creates what <paramref name="spec"/> asks for and returns the (first) server, ready for SSH.</summary>
	public static async Task<Server> CreateAsync(JfriDb db, Vault vault, IServerProvider provider, Connection connection, NewServerSpec spec, App app, Deployment deployment, Action<string> log, TimeSpan poll, CancellationToken ct)
	{
		var nodes = spec.Nodes > 1 ? spec.Nodes : 1;
		var balancer = provider as ILoadBalancerProvider;
		if (nodes > 1 && (balancer is null || !provider.Info.SupportsClusters))
		{
			throw new DeploymentFailedException("Creating the server", $"Jfri can't put a load balancer in front of servers on {provider.Info.Name}. Clusters run on DigitalOcean and Hetzner Cloud.");
		}
		var token = vault.Unprotect(connection.EncryptedToken);
		var servers = new List<Server>();
		for (var i = 0; i < nodes; i++)
		{
			var name = ServerProviders.ServerName(app.Name);
			var keys = await SshKeys.GenerateAsync(name, ct);
			var server = new Server
			{
				Name = name,
				Provider = spec.Provider,
				ConnectionId = connection.Id,
				Region = spec.Region,
				Size = spec.Size,
				User = "root",
				EncryptedPrivateKey = vault.Protect(keys.PrivateKey),
				PublicKey = keys.PublicKey,
				Status = ServerStatus.Provisioning,
				Nodes = i == 0 ? nodes : 1,
				PrimaryServerId = i == 0 ? null : servers[0].Id,
				EncryptedClusterToken = i == 0 && nodes > 1 ? vault.Protect(RandomNumberGenerator.GetString(TokenAlphabet, 48)) : null,
			};
			db.Servers.Add(server);
			await db.SaveChangesAsync(ct);
			servers.Add(server);
			if (i == 0)
			{
				deployment.ServerId = server.Id;
			}
			log(i == 0
				? $"==> {DeploymentSteps.CreatingServer} {name} on {provider.Info.Name} ({spec.Size} in {spec.Region}){(nodes > 1 ? $", the first of {nodes}" : "")}"
				: $"Creating server {name} ({i + 1} of {nodes})");
			ProvisionedServer created;
			try
			{
				created = await provider.CreateAsync(token, new CreateServerRequest(name, spec.Region, spec.Size, keys.PublicKey, spec.Backups), ct);
			}
			catch
			{
				server.Status = ServerStatus.Failed;
				await db.SaveChangesAsync(CancellationToken.None);
				throw;
			}
			server.ProviderServerId = created.Id;
			// A warning means an optional step after creation (turning on backups) failed.
			server.ProviderBackups = spec.Backups && created.Warning is null;
			await db.SaveChangesAsync(ct);
			if (created.Warning is not null)
			{
				log($"Warning: {created.Warning}");
			}
		}

		log(nodes > 1 ? $"{nodes} servers created; waiting for them to boot" : $"Server id {servers[0].ProviderServerId} created; waiting for it to boot");
		var deadline = DateTime.UtcNow.AddMinutes(10);
		foreach (var server in servers)
		{
			var current = await provider.GetAsync(token, server.ProviderServerId!, ct);
			while (current.Ipv4 is null || !current.Running)
			{
				if (DateTime.UtcNow > deadline)
				{
					server.Status = ServerStatus.Failed;
					await db.SaveChangesAsync(ct);
					throw new DeploymentFailedException("Creating the server", $"{server.Name} didn't start within 10 minutes. Check the provider console; it may still be billing.");
				}
				await Task.Delay(poll, ct);
				current = await provider.GetAsync(token, server.ProviderServerId!, ct);
			}
			server.Host = current.Ipv4;
			await db.SaveChangesAsync(ct);
		}

		var primary = servers[0];
		if (nodes > 1)
		{
			log($"Creating the {provider.Info.Name} load balancer in front of the {nodes} servers");
			var lb = await balancer!.CreateLoadBalancerAsync(token, $"{primary.Name}-lb", spec.Region, servers.Select(s => s.ProviderServerId!).ToList(), ct);
			primary.LoadBalancerId = lb.Id;
			await db.SaveChangesAsync(ct);
			var lbDeadline = DateTime.UtcNow.AddMinutes(10);
			while (!lb.Ready || lb.Ipv4 is null)
			{
				if (DateTime.UtcNow > lbDeadline)
				{
					throw new DeploymentFailedException("Creating the server", "The load balancer didn't come up within 10 minutes. Check the provider console; it may still be billing.");
				}
				await Task.Delay(poll, ct);
				lb = await balancer.GetLoadBalancerAsync(token, lb.Id, ct);
			}
			primary.LoadBalancerIp = lb.Ipv4;
			log($"Load balancer is up at {lb.Ipv4}");
		}
		foreach (var server in servers)
		{
			server.Status = ServerStatus.Ready;
		}
		// Remember it right away: if a later step fails, the retry goes to these servers instead of buying more.
		app.ServerId = primary.Id;
		await db.SaveChangesAsync(ct);
		log(nodes > 1 ? $"Servers are up at {string.Join(", ", servers.Select(s => s.Host))}" : $"Server is up at {primary.Host}");
		return primary;
	}

	/// <summary>
	/// Turns on the provider's whole-server backups for the servers an app runs on when its level has
	/// them. Never turns them off: at Hetzner and Linode that deletes every existing backup at once, so a
	/// lower level leaves them on and the log says how to stop paying for them. Failures are warnings:
	/// the app still deploys, and the log says to change it in the provider's console.
	/// </summary>
	public static async Task SyncBackupsAsync(JfriDb db, Vault vault, IEnumerable<IServerProvider> providers, Server primary, App app, bool want, Action<string> log, CancellationToken ct)
	{
		if (primary.ProviderServerId is null || primary.ConnectionId is null || providers.FirstOrDefault(p => p.Info.Id == primary.Provider) is not { } provider)
		{
			if (want)
			{
				log($"Note: {primary.Name} isn't a server Jfri created, so there are no provider backups to turn on. Copy /var/lib/jfri/backups off the machine yourself.");
			}
			return;
		}
		var servers = new List<Server> { primary };
		servers.AddRange(await db.Servers.Where(s => s.PrimaryServerId == primary.Id).OrderBy(s => s.Id).ToListAsync(ct));
		if (!want)
		{
			if (servers.Any(s => s.ProviderBackups == true))
			{
				log($"Note: {provider.Info.Name} backups stay on for {primary.Name} (and are still billed). Jfri never turns them off, because that deletes the existing copies; do it in the {provider.Info.Name} console if you're sure.");
			}
			return;
		}
		var pending = servers.Where(s => s.ProviderServerId is not null && s.ProviderBackups != true).ToList();
		if (pending.Count == 0)
		{
			return;
		}
		var connection = await db.Connections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == primary.ConnectionId, ct);
		if (connection is null)
		{
			log($"Warning: Jfri no longer has a {provider.Info.Name} token, so it couldn't turn on backups. Turn them on in the {provider.Info.Name} console.");
			return;
		}
		var token = vault.Unprotect(connection.EncryptedToken);
		foreach (var server in pending)
		{
			try
			{
				await provider.EnableBackupsAsync(token, server.ProviderServerId!, ct);
				server.ProviderBackups = true;
				await db.SaveChangesAsync(ct);
				log($"Turned on {provider.Info.Name} backups for {server.Name}");
			}
			catch (Exception ex) when (ex is ProviderApiException or HttpRequestException)
			{
				log($"Warning: couldn't turn on {provider.Info.Name} backups for {server.Name} ({ex.Message}). Turn them on in the {provider.Info.Name} console.");
			}
		}
	}
}
