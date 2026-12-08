using Jfri.Core.Planning;

namespace Jfri.Core.Pricing;

/// <summary>Picks the cheapest server that comfortably fits the plan on each provider and prices it.</summary>
public static class CostEstimator
{
	/// <summary>SQL Server images are x86-64 only.</summary>
	public static bool NeedsX86(DeploymentPlan plan) => plan.Services.Any(s => s.Kind == Analysis.ServiceKind.SqlServer);

	/// <summary>Whether the plan can run on the server type at all (the minimum, not the comfortable size).</summary>
	public static bool CanRun(ServerType type, DeploymentPlan plan) =>
		(!NeedsX86(plan) || type.Architecture == "x86") && Fits(type, 1, plan.Resources.MinimumMemoryMb, plan.Resources.DiskGb);

	public static List<CostQuote> Estimate(DeploymentPlan plan, IEnumerable<ProviderPricing> pricing)
	{
		var needsX86 = NeedsX86(plan);
		var quotes = new List<CostQuote>();
		foreach (var p in pricing)
		{
			var quote = Quote(plan.Resources, plan.Backups.ProviderBackups, needsX86, p, plan.Nodes);
			if (quote is not null)
			{
				quotes.Add(quote);
			}
		}
		return [.. quotes.OrderBy(q => q.TotalUsd)];
	}

	/// <param name="nodes">Servers in the cluster; above one, <paramref name="need"/> is per server and the provider's load balancer is added.</param>
	public static CostQuote? Quote(ResourceEstimate need, bool providerBackups, bool needsX86, ProviderPricing pricing, int nodes = 1)
	{
		if (nodes > 1 && !pricing.Provider.SupportsClusters)
		{
			return null;
		}
		var candidates = pricing.ServerTypes
			.Where(t => !needsX86 || t.Architecture == "x86")
			.Where(t => t.Regions is null || t.Regions.Count == 0 || t.Regions.Contains(pricing.Provider.DefaultRegion))
			.OrderBy(t => t.MonthlyPrice)
			.ThenByDescending(t => t.MemoryMb)
			.ToList();
		var recommended = candidates.FirstOrDefault(t => Fits(t, need.VCpu, need.MemoryMb, need.DiskGb));
		if (recommended is null)
		{
			return null;
		}
		var minimum = candidates.FirstOrDefault(t => t.MonthlyPrice < recommended.MonthlyPrice && Fits(t, 1, need.MinimumMemoryMb, need.DiskGb));
		var count = nodes > 1 ? $"{nodes} × " : "";
		var lines = new List<CostLine> { new($"{count}{recommended.Name}: {recommended.VCpu:0.#} vCPU, {recommended.MemoryMb / 1024.0:0.#} GB RAM, {recommended.DiskGb} GB disk", recommended.MonthlyPrice * nodes) };
		if (providerBackups)
		{
			var backup = recommended.BackupMonthlyPrice ?? Math.Round(recommended.MonthlyPrice * pricing.BackupFraction, 2);
			lines.Add(new($"Provider backups (whole-server{(nodes > 1 ? ", each server" : "")})", backup * nodes));
		}
		if (nodes > 1)
		{
			lines.Add(new($"{pricing.Provider.Name} load balancer (catalog price, {ProviderCatalog.CatalogDate})", pricing.Provider.LoadBalancerMonthly!.Value));
		}
		var total = lines.Sum(l => l.Monthly);
		var notes = new List<string>(pricing.Notes);
		if (recommended.Architecture == "arm")
		{
			notes.Add("Arm64 server: every base image Jfri uses is multi-arch.");
		}
		return new CostQuote(
			pricing.Provider,
			recommended,
			pricing.Provider.DefaultRegion,
			lines,
			total,
			pricing.Currency,
			pricing.Currency == "EUR" ? Math.Round(total * ProviderCatalog.ApproxUsdPerEur, 2) : total,
			pricing.Live,
			pricing.AsOf,
			notes,
			minimum);
	}

	static bool Fits(ServerType t, double vcpu, int memoryMb, int diskGb) =>
		t.VCpu >= vcpu && t.MemoryMb >= memoryMb * 0.97 && t.DiskGb >= diskGb;
}
