using System.Security.Cryptography;
using Jfri.Core.Execution;
using Jfri.Core.Planning;
using Jfri.Core.Providers;
using Jfri.Web.Data;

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
}
