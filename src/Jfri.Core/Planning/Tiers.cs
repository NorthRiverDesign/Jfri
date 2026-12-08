using System.Text.Json;
using Jfri.Core.Analysis;

namespace Jfri.Core.Planning;

/// <summary>How much infrastructure an app runs on, from the cheapest to the most resilient.</summary>
public enum Tier
{
	/// <summary>One small server running Docker Compose. Nightly database dumps stay on the server.</summary>
	LowestCost,
	/// <summary>Lowest cost plus the provider's whole-server backups, so a copy lives off the machine.</summary>
	BackedUp,
	/// <summary>One server running Kubernetes: replicas, rolling deploys, self-healing, autoscaling, provider backups.</summary>
	Resilient,
	/// <summary>Three servers behind the provider's load balancer: survives losing a server.</summary>
	HighAvailability,
}

/// <summary>
/// The levels on the app page's slider. A level is a view over the options Jfri already stores
/// (runtime, servers, provider backups); nothing new is saved, so an app's level is always what its plan does.
/// </summary>
public static class Tiers
{
	public static IReadOnlyList<Tier> All { get; } = [Tier.LowestCost, Tier.BackedUp, Tier.Resilient, Tier.HighAvailability];

	/// <summary>The level a plan runs at.</summary>
	public static Tier Of(DeploymentPlan plan) =>
		plan.IsCluster ? Tier.HighAvailability
		: plan.Runtime == RuntimeKind.Kubernetes ? Tier.Resilient
		: plan.Backups.ProviderBackups ? Tier.BackedUp
		: Tier.LowestCost;

	/// <summary>A copy of <paramref name="options"/> set up for <paramref name="tier"/>; everything else is kept.</summary>
	public static PlanOptions With(PlanOptions options, Tier tier)
	{
		var copy = JsonSerializer.Deserialize<PlanOptions>(JsonSerializer.Serialize(options))!;
		copy.Runtime = tier is Tier.LowestCost or Tier.BackedUp ? RuntimeKind.Compose : RuntimeKind.Kubernetes;
		copy.Nodes = tier == Tier.HighAvailability ? DeploymentPlan.ClusterNodes : 1;
		copy.ProviderBackups = tier != Tier.LowestCost;
		copy.WebReplicas = null;
		return copy;
	}

	public static string Name(Tier tier) => tier switch
	{
		Tier.LowestCost => "Lowest cost",
		Tier.BackedUp => "Backed up",
		Tier.Resilient => "Resilient",
		_ => "High availability",
	};

	/// <summary>Short words for parsing (CLI): lowest, backed-up, resilient, ha.</summary>
	public static Tier? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
	{
		"lowest" or "lowest-cost" or "0" => Tier.LowestCost,
		"backed-up" or "backedup" or "backups" or "1" => Tier.BackedUp,
		"resilient" or "2" => Tier.Resilient,
		"ha" or "high-availability" or "3" => Tier.HighAvailability,
		_ => null,
	};

	/// <summary>What the level gives this app, in plain words.</summary>
	public static string Describe(Tier tier, RepositoryProfile profile)
	{
		var sqlite = profile.Needs(ServiceKind.Sqlite);
		return tier switch
		{
			Tier.LowestCost => "One small server running Docker Compose: HTTPS, a private database with nightly dumps on the server, and automatic restarts. "
				+ "Deploys hold requests for a few seconds while the new version starts. If the server's disk fails, everything on it goes too. "
				+ "Builds run on the server, so on the smallest sizes they're slow.",
			Tier.BackedUp => "Everything in Lowest cost, plus the provider's whole-server backups, so a copy of your data lives off the machine.",
			Tier.Resilient => sqlite
				? "One server running Kubernetes: health checks that replace a stuck app, and the provider's backups. SQLite apps run one copy, so deploys pause briefly."
				: "One server running Kubernetes: two or more copies of the web app behind its load balancer, rolling deploys without downtime, health checks that replace stuck copies, autoscaling under load, and the provider's backups. Other apps can share the server.",
			_ => "Three servers behind the provider's load balancer: keeps serving if a whole server fails. The database and files are replicated to every server. DigitalOcean and Hetzner Cloud; beta.",
		};
	}

	/// <summary>When moving up to the level pays off.</summary>
	public static string WorthIt(Tier tier) => tier switch
	{
		Tier.BackedUp => "Worth it once the server holds anything you'd miss: the provider keeps whole-server copies you can restore in minutes.",
		Tier.Resilient => "Worth it when people rely on the app: deploys and crashed processes no longer interrupt it.",
		Tier.HighAvailability => "Worth it when losing a whole server for an hour would cost more than the extra servers.",
		_ => "",
	};

	/// <summary>Why the level can't run this app, or null if it can.</summary>
	public static string? Unavailable(Tier tier, RepositoryProfile profile) =>
		tier == Tier.HighAvailability && profile.Needs(ServiceKind.Sqlite)
			? "SQLite keeps its data in a file on one server. Move the app to PostgreSQL or MySQL to run it on three."
			: null;

	/// <summary>
	/// The cheapest level that protects what the app keeps: an app with a database or uploads gets
	/// off-machine backups, a stateless app the smallest setup.
	/// </summary>
	public static (Tier Tier, string Reason) Recommend(RepositoryProfile profile)
	{
		var keepsData = profile.Services.Any(s => s.Kind != ServiceKind.Redis) || profile.PersistentPaths.Count > 0;
		return keepsData
			? (Tier.BackedUp, "it keeps data on the server (a database or uploads), and the provider's backups keep a copy off the machine.")
			: (Tier.LowestCost, "it keeps no data on the server, so if the server fails Jfri can deploy it again from the repository.");
	}
}
