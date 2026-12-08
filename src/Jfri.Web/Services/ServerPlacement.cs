using Jfri.Core.Execution;
using Jfri.Core.Planning;
using Jfri.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace Jfri.Web.Services;

/// <summary>Whether an app can run on a server next to the apps already there.</summary>
public static class ServerPlacement
{
	/// <summary>
	/// The server a deploy goes to without buying one: the server it names, or else the app's own server
	/// (an earlier run created it, or the same deploy was queued twice). Null means create a new server.
	/// Refuses to move a deployed app: a second server would start with an empty database and leave the
	/// first one running, and billing, without Jfri tracking it.
	/// </summary>
	public static async Task<(Server Server, bool Reused)?> ExistingTargetAsync(JfriDb db, App app, Deployment deployment, CancellationToken ct)
	{
		if (deployment.ServerId is { } serverId)
		{
			var named = await db.Servers.FirstOrDefaultAsync(s => s.Id == serverId, ct)
				?? throw new DeploymentFailedException("Choosing the server", "The selected server no longer exists.");
			if (app.ServerId is { } appServer && appServer != serverId)
			{
				throw new DeploymentFailedException("Choosing the server", $"{app.Name} already runs on another server, with its database. Take it down there first; Jfri doesn't move apps between servers.");
			}
			return (named, false);
		}
		if (app.ServerId is { } ownId && await db.Servers.FirstOrDefaultAsync(s => s.Id == ownId, ct) is { } own)
		{
			if (own.Status != ServerStatus.Ready || own.Host.Length == 0)
			{
				throw new DeploymentFailedException("Choosing the server", $"{app.Name} belongs to {own.Name}, which isn't ready. Remove it on the Connections page, then deploy again.");
			}
			return (own, true);
		}
		return null;
	}

	/// <summary>Returns why <paramref name="app"/> can't go on <paramref name="server"/>, or null if it can.</summary>
	public static async Task<string?> ProblemAsync(JfriDb db, App app, DeploymentPlan plan, Server server, CancellationToken ct)
	{
		if (server.PrimaryServerId is not null)
		{
			return $"{server.Name} is one of a cluster's servers. Deploy to the cluster's first server instead.";
		}
		if (server.Nodes != plan.Nodes)
		{
			return plan.IsCluster
				? $"{server.Name} is a single server; this app is planned for a {plan.Nodes}-server cluster."
				: $"{server.Name} leads a {server.Nodes}-server cluster; set this app to run on {server.Nodes} servers to use it.";
		}
		if (server.Runtime is not null && server.Runtime != plan.Runtime.ToString())
		{
			return $"{server.Name} already runs {server.Runtime}; this app is planned for {plan.Runtime}. Pick another server or change the app's runtime.";
		}
		var others = await db.Apps.AsNoTracking().Where(a => a.Id != app.Id && a.ServerId == server.Id).OrderBy(a => a.Name).ToListAsync(ct);
		if (others.Count == 0)
		{
			return null;
		}
		if (plan.Runtime == RuntimeKind.Compose || server.Runtime == nameof(RuntimeKind.Compose))
		{
			return $"{server.Name} already runs {others[0].Name}. A Compose server runs one app, because its Caddy proxy owns ports 80 and 443. Pick another server, take {others[0].Name} down, or use Kubernetes.";
		}
		if (server.Host.Length > 0)
		{
			var host = DeploymentEngine.PublicHost(plan.Domain, server.PublicAddress, app.Name);
			foreach (var other in others)
			{
				if (string.Equals(DeploymentEngine.PublicHost(AppService.Options(other).Domain, server.PublicAddress, other.Name), host, StringComparison.OrdinalIgnoreCase))
				{
					return $"{other.Name} on {server.Name} is already served at {host}. Give this app its own domain.";
				}
			}
		}
		return null;
	}
}
