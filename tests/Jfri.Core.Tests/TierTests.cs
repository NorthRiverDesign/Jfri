using System.Net;
using System.Text.Json;
using Jfri.Core.Planning;
using Jfri.Core.Pricing;
using Jfri.Core.Providers;

namespace Jfri.Core.Tests;

/// <summary>The infrastructure slider: levels, recommendations, sizing and what each level costs.</summary>
public sealed class TierTests
{
	static readonly string[] Deployable = ["laravel-mysql", "laravel-sqlite", "aspnet-postgres", "next-prisma", "django-celery", "go-api", "static-site", "php-plain", "dockerfile-only"];

	static DeploymentPlan At(string fixture, Tier tier) => Planner.Plan(Fixtures.Analyze(fixture), Tiers.With(new PlanOptions(), tier), fixture);

	static IReadOnlyList<ProviderPricing> Catalog => ProviderCatalog.All.Select(ProviderCatalog.Fallback).ToList();

	[Fact]
	public void Each_level_is_a_setup_and_reads_back_from_its_plan()
	{
		var options = new PlanOptions { Domain = "shop.example.com", SecretSettings = ["STRIPE_SECRET"], WebReplicas = 5 };
		foreach (var tier in Tiers.All)
		{
			var plan = Planner.Plan(Fixtures.Analyze("laravel-mysql"), Tiers.With(options, tier), "shop");
			Assert.Equal(tier, Tiers.Of(plan));
			// Everything that isn't the level is kept, and the original isn't touched.
			Assert.Equal("shop.example.com", plan.Domain);
			Assert.Contains(plan.Secrets, s => s.Name == "STRIPE_SECRET");
		}
		Assert.Equal((RuntimeKind.Kubernetes, 5), (options.Runtime, options.WebReplicas));

		var lowest = At("laravel-mysql", Tier.LowestCost);
		Assert.Equal((RuntimeKind.Compose, 1, false), (lowest.Runtime, lowest.Nodes, lowest.Backups.ProviderBackups));
		Assert.True(lowest.Backups.Enabled, "nightly dumps stay on at the lowest level");
		Assert.Contains(lowest.Warnings, w => w.Contains("Backed up", StringComparison.Ordinal));
		Assert.True(At("laravel-mysql", Tier.BackedUp).Backups.ProviderBackups);
		Assert.Equal(3, At("laravel-mysql", Tier.HighAvailability).Nodes);

		Assert.Equal(Tier.HighAvailability, Tiers.Parse("ha"));
		Assert.Equal(Tier.BackedUp, Tiers.Parse("Backed-Up"));
		Assert.Null(Tiers.Parse("gold"));
	}

	[Fact]
	public void Jfri_recommends_backups_for_apps_that_keep_data_and_the_smallest_setup_otherwise()
	{
		Assert.Equal(Tier.LowestCost, Tiers.Recommend(Fixtures.Analyze("static-site")).Tier);
		Assert.Equal(Tier.LowestCost, Tiers.Recommend(Fixtures.Analyze("php-plain")).Tier);
		foreach (var fixture in new[] { "laravel-mysql", "laravel-sqlite", "aspnet-postgres", "next-prisma" })
		{
			Assert.Equal(Tier.BackedUp, Tiers.Recommend(Fixtures.Analyze(fixture)).Tier);
		}
		// SQLite can't run on three servers.
		Assert.NotNull(Tiers.Unavailable(Tier.HighAvailability, Fixtures.Analyze("laravel-sqlite")));
		Assert.Null(Tiers.Unavailable(Tier.HighAvailability, Fixtures.Analyze("laravel-mysql")));
		Assert.Contains("one copy", Tiers.Describe(Tier.Resilient, Fixtures.Analyze("laravel-sqlite")));
	}

	[Fact]
	public void The_lowest_levels_get_the_smallest_server_that_runs_the_app()
	{
		foreach (var fixture in Deployable)
		{
			var plan = At(fixture, Tier.LowestCost);
			Assert.Equal(Math.Max(plan.Resources.MinimumMemoryMb, 1024), plan.Resources.MemoryMb);
		}
		var laravel = At("laravel-mysql", Tier.LowestCost);
		// 20 GB system + the database twice (data and dumps) + the cache once + uploads.
		Assert.Equal(20 + 10 * 2 + 1 + 5, laravel.Resources.DiskGb);
		Assert.Contains(laravel.Decisions, d => d.StartsWith("Server: the smallest one", StringComparison.Ordinal));
		Assert.Equal("s-1vcpu-2gb", CostEstimator.Quote(laravel.Resources, false, false, ProviderCatalog.Fallback(ProviderCatalog.DigitalOcean))!.Server.Id);
		Assert.Equal("s-1vcpu-1gb", CostEstimator.Quote(At("static-site", Tier.LowestCost).Resources, false, false, ProviderCatalog.Fallback(ProviderCatalog.DigitalOcean))!.Server.Id);
	}

	[Fact]
	public void Moving_the_slider_up_never_gets_cheaper()
	{
		foreach (var fixture in Deployable)
		{
			var profile = Fixtures.Analyze(fixture);
			var prices = Tiers.All
				.Where(t => Tiers.Unavailable(t, profile) is null)
				.Select(t => CostEstimator.Estimate(At(fixture, t), Catalog).First().TotalUsd)
				.ToList();
			Assert.True(prices.SequenceEqual(prices.Order()), $"{fixture}: {string.Join(" < ", prices)}");
		}
		foreach (var fixture in new[] { "laravel-mysql", "php-plain", "static-site" })
		{
			var lowest = CostEstimator.Estimate(At(fixture, Tier.LowestCost), Catalog).First().TotalUsd;
			var resilient = CostEstimator.Estimate(At(fixture, Tier.Resilient), Catalog).First().TotalUsd;
			Assert.True(lowest < resilient, $"{fixture}: lowest {lowest}, resilient {resilient}");
		}
	}

	[Fact]
	public async Task Every_provider_turns_on_whole_server_backups()
	{
		async Task<(HttpMethod Method, string Url, string? Body)> Call(Func<HttpClient, IServerProvider> create)
		{
			var handler = new FakeHttpHandler((_, _) => (HttpStatusCode.OK, "{}"));
			await create(new HttpClient(handler)).EnableBackupsAsync("tok", "42", CancellationToken.None);
			var request = Assert.Single(handler.Requests);
			return (request.Method, request.Url, request.Body);
		}
		static string? Field(string? body, string name) => JsonDocument.Parse(body!).RootElement.GetProperty(name).GetString();

		var hetzner = await Call(http => new HetznerProvider(http));
		Assert.Equal((HttpMethod.Post, "https://api.hetzner.cloud/v1/servers/42/actions/enable_backup"), (hetzner.Method, hetzner.Url));
		var digitalOcean = await Call(http => new DigitalOceanProvider(http));
		Assert.Equal("https://api.digitalocean.com/v2/droplets/42/actions", digitalOcean.Url);
		Assert.Equal("enable_backups", Field(digitalOcean.Body, "type"));
		var vultr = await Call(http => new VultrProvider(http));
		Assert.Equal((HttpMethod.Patch, "https://api.vultr.com/v2/instances/42"), (vultr.Method, vultr.Url));
		Assert.Equal("enabled", Field(vultr.Body, "backups"));
		Assert.Equal("https://api.linode.com/v4/linode/instances/42/backups/enable", (await Call(http => new LinodeProvider(http))).Url);
		// No provider client can turn them off: at Hetzner and Linode that deletes every existing backup.
		Assert.DoesNotContain(typeof(IServerProvider).GetMethods(), m => m.Name.Contains("Disable", StringComparison.Ordinal) || m.Name.StartsWith("SetBackups", StringComparison.Ordinal));
	}
}
