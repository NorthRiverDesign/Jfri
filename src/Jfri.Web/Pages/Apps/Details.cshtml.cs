using System.Text.Json;
using Jfri.Core.Analysis;
using Jfri.Core.Planning;
using Jfri.Core.Pricing;
using Jfri.Web.Data;
using Jfri.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Jfri.Web.Pages.Apps;

public sealed class DetailsModel(JfriDb db, AppService apps, Vault vault, DeploymentScheduler scheduler) : PageModel
{
	public App App { get; private set; } = null!;
	public RepositoryProfile Profile { get; private set; } = new();
	public PlanOptions Options { get; private set; } = new();
	public DeploymentPlan? Plan { get; private set; }
	public List<CostQuote> Quotes { get; private set; } = [];
	public List<Deployment> Deployments { get; private set; } = [];
	/// <summary>The server the app runs on, if it's deployed.</summary>
	public Server? Server { get; private set; }
	/// <summary>Servers Jfri already manages that this app could join (cheapest option: no new server).</summary>
	public List<Server> AvailableServers { get; private set; } = [];

	/// <summary>One stop on the level slider.</summary>
	/// <param name="Cheapest">The cheapest provider quote for the level, if any provider can run it.</param>
	/// <param name="SharedServer">A server Jfri already runs that the app could join at this level, for nothing extra.</param>
	/// <param name="Unavailable">Why the app can't run at this level at all.</param>
	/// <param name="Blocked">Why the deployed app can't move to this level in place.</param>
	public sealed record TierChoice(Tier Tier, string Name, string Description, CostQuote? Cheapest, Server? SharedServer, string? Unavailable, string? Blocked);

	public List<TierChoice> Tiers { get; private set; } = [];
	public Tier CurrentTier { get; private set; }
	public Tier RecommendedTier { get; private set; }
	public string RecommendedReason { get; private set; } = "";
	/// <summary>Names of the user's secret settings (values are never shown).</summary>
	public List<string> SecretNames { get; private set; } = [];
	public string WebhookUrl { get; private set; } = "";
	public string WebhookSecret { get; private set; } = "";
	public string? Error { get; private set; }

	public async Task<IActionResult> OnGetAsync(int id, CancellationToken ct)
	{
		if (!await LoadAsync(id, ct))
		{
			return NotFound();
		}
		return Page();
	}

	public async Task<IActionResult> OnPostAnalyzeAsync(int id, CancellationToken ct)
	{
		var app = await db.Apps.FirstOrDefaultAsync(a => a.Id == id, ct);
		if (app is null)
		{
			return NotFound();
		}
		Error = await apps.AnalyzeAsync(app, ct);
		if (Error is null)
		{
			TempData["Message"] = "Re-analyzed the latest commit.";
			return Redirect($"/apps/{id}");
		}
		await LoadAsync(id, ct);
		return Page();
	}

	/// <summary>Saves the detail settings. The level slider (<see cref="OnPostTierAsync"/>) owns runtime, servers and provider backups.</summary>
	public async Task<IActionResult> OnPostOptionsAsync(int id, string? domain, string? acmeEmail, int? databaseStorageGb, string? extraEnvironment, CancellationToken ct)
	{
		var app = await db.Apps.FirstOrDefaultAsync(a => a.Id == id, ct);
		if (app is null)
		{
			return NotFound();
		}
		var options = AppService.Options(app);
		domain = domain?.Trim().ToLowerInvariant();
		if (!string.IsNullOrEmpty(domain) && (Uri.CheckHostName(domain) != UriHostNameType.Dns || !domain.Contains('.')))
		{
			Error = "That domain doesn't look like a hostname (e.g. app.example.com).";
			await LoadAsync(id, ct);
			return Page();
		}
		options.Domain = string.IsNullOrEmpty(domain) ? null : domain;
		options.AcmeEmail = string.IsNullOrWhiteSpace(acmeEmail) || !acmeEmail.Contains('@') ? null : acmeEmail.Trim();
		options.DatabaseStorageGb = Math.Clamp(databaseStorageGb ?? options.DatabaseStorageGb, 1, 500);
		options.ExtraEnvironment = ParseEnvironment(extraEnvironment);
		app.OptionsJson = JsonSerializer.Serialize(options, AppService.Json);
		await db.SaveChangesAsync(ct);
		TempData["Message"] = "Plan updated.";
		return Redirect($"/apps/{id}");
	}

	/// <summary>
	/// Moves the app to a level on the slider. Before the first deploy anything goes. A deployed app can
	/// only change in place (Lowest cost and Backed up share a setup); anything else needs a new setup,
	/// and Jfri doesn't move data between setups.
	/// </summary>
	public async Task<IActionResult> OnPostTierAsync(int id, int? tier, CancellationToken ct)
	{
		var app = await db.Apps.FirstOrDefaultAsync(a => a.Id == id, ct);
		if (app is null)
		{
			return NotFound();
		}
		var profile = AppService.Profile(app);
		if (tier is not { } value || !Enum.IsDefined((Tier)value) || !profile.IsDeployable)
		{
			return Redirect($"/apps/{id}");
		}
		var target = (Tier)value;
		var options = AppService.Options(app);
		var current = Planner.Plan(profile, options, app.Name);
		var next = Jfri.Core.Planning.Tiers.With(options, target);
		var nextPlan = Planner.Plan(profile, next, app.Name);
		Error = Jfri.Core.Planning.Tiers.Unavailable(target, profile);
		if (Error is null && app.ServerId is not null && !SameSetup(current, nextPlan))
		{
			Error = await BlockedAsync(app, target, ct);
		}
		if (Error is not null)
		{
			await LoadAsync(id, ct);
			return Page();
		}
		var changed = Jfri.Core.Planning.Tiers.Of(current) != target;
		app.OptionsJson = JsonSerializer.Serialize(next, AppService.Json);
		await db.SaveChangesAsync(ct);
		TempData["Message"] = !changed ? $"{app.Name} already runs at {Jfri.Core.Planning.Tiers.Name(target)}."
			: app.ServerId is null ? $"{app.Name} is now planned as {Jfri.Core.Planning.Tiers.Name(target)}."
			: current.Backups.ProviderBackups && !nextPlan.Backups.ProviderBackups
				? $"{app.Name} is now {Jfri.Core.Planning.Tiers.Name(target)}. The provider's backups stay on, and billed: turning them off in the provider's console deletes the existing copies, so Jfri leaves that to you."
			: $"{app.Name} is now {Jfri.Core.Planning.Tiers.Name(target)}. Redeploy to apply it.";
		return Redirect($"/apps/{id}#level");
	}

	/// <summary>Two plans run on the same kind of setup, so a deployed app can switch between them in place.</summary>
	static bool SameSetup(DeploymentPlan a, DeploymentPlan b) => a.Runtime == b.Runtime && a.Nodes == b.Nodes;

	async Task<string> BlockedAsync(App app, Tier target, CancellationToken ct)
	{
		var server = await db.Servers.AsNoTracking().FirstOrDefaultAsync(s => s.Id == app.ServerId, ct);
		// A first deploy that never finished leaves a server but no data: the way out is different.
		var ran = await db.Deployments.AnyAsync(d => d.AppId == app.Id && d.ServerId == app.ServerId && d.Status == DeploymentStatus.Succeeded && d.Kind != DeploymentKind.Teardown, ct);
		if (!ran && !await db.Apps.AnyAsync(a => a.Id != app.Id && a.ServerId == app.ServerId, ct))
		{
			return $"{app.Name}'s first deploy to {server?.Name ?? "its server"} never finished, so there's no data there yet. To use {Jfri.Core.Planning.Tiers.Name(target)}, remove {server?.Name ?? "the server"} on the Connections page (destroying it there if Jfri created it), then pick the level again.";
		}
		return $"{app.Name} already runs on {server?.Name ?? "its server"}. {Jfri.Core.Planning.Tiers.Name(target)} needs a new setup, and Jfri doesn't move data between setups yet: "
			+ $"taking the app down deletes its database (the nightly dumps stay in /var/lib/jfri/backups/{app.Name}). Take it down first if you want to start over at this level.";
	}

	/// <summary>Saves a secret setting. The value is encrypted and never rendered back; it applies on the next deploy.</summary>
	public async Task<IActionResult> OnPostSetSecretAsync(int id, string? name, string? value, CancellationToken ct)
	{
		var app = await db.Apps.FirstOrDefaultAsync(a => a.Id == id, ct);
		if (app is null)
		{
			return NotFound();
		}
		name = name?.Trim() ?? "";
		value = value?.Trim() ?? "";
		Error = Planner.ManagedSecrets.Contains(name) ? $"Jfri generates {name} and the database or cache is set up with it, so it can't be replaced."
			: !Planner.IsSecretSettingName(name) ? "Secret names use capital letters, digits and underscores, like STRIPE_SECRET."
			: value.Length == 0 ? "Enter a value."
			: value.Contains('\n') || value.Contains('\r') ? "Values must be a single line. Base64-encode multi-line keys."
			: value.Length > 32 * 1024 ? "That value is too long (32 KB at most)."
			: null;
		if (Error is not null)
		{
			await LoadAsync(id, ct);
			return Page();
		}
		var values = vault.UnprotectMap(app.EncryptedUserSecrets);
		values[name] = value;
		app.EncryptedUserSecrets = vault.ProtectMap(values);
		var options = AppService.Options(app);
		if (!options.SecretSettings.Contains(name))
		{
			options.SecretSettings.Add(name);
		}
		options.ExtraEnvironment.Remove(name);
		app.OptionsJson = JsonSerializer.Serialize(options, AppService.Json);
		await db.SaveChangesAsync(ct);
		TempData["Message"] = $"Saved {name}. It applies on the next deploy.";
		return Redirect($"/apps/{id}#secrets");
	}

	public async Task<IActionResult> OnPostRemoveSecretAsync(int id, string? name, CancellationToken ct)
	{
		var app = await db.Apps.FirstOrDefaultAsync(a => a.Id == id, ct);
		if (app is null)
		{
			return NotFound();
		}
		var values = vault.UnprotectMap(app.EncryptedUserSecrets);
		var options = AppService.Options(app);
		if (name is not null && (values.Remove(name) | options.SecretSettings.Remove(name)))
		{
			app.EncryptedUserSecrets = values.Count == 0 ? null : vault.ProtectMap(values);
			app.OptionsJson = JsonSerializer.Serialize(options, AppService.Json);
			await db.SaveChangesAsync(ct);
			TempData["Message"] = $"Removed {name}. It's gone from the server after the next deploy.";
		}
		return Redirect($"/apps/{id}#secrets");
	}

	/// <summary>Queues deleting the app from its server. Needs the app's name typed in, since it deletes the database.</summary>
	public async Task<IActionResult> OnPostTakeDownAsync(int id, string? confirmName, CancellationToken ct)
	{
		var app = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);
		if (app is null)
		{
			return NotFound();
		}
		if (app.ServerId is null)
		{
			TempData["Message"] = $"{app.Name} isn't deployed anywhere.";
			return Redirect($"/apps/{id}");
		}
		if (!string.Equals(confirmName?.Trim(), app.Name, StringComparison.Ordinal))
		{
			Error = $"Type {app.Name} to confirm taking it down.";
			await LoadAsync(id, ct);
			return Page();
		}
		var teardown = await scheduler.QueueTeardownAsync(app, ct);
		return Redirect($"/deployments/{teardown.Id}");
	}

	public async Task<IActionResult> OnPostDeleteAsync(int id, string? confirmName, CancellationToken ct)
	{
		var app = await db.Apps.FirstOrDefaultAsync(a => a.Id == id, ct);
		if (app is null)
		{
			return Redirect("/");
		}
		if (!string.Equals(confirmName?.Trim(), app.Name, StringComparison.Ordinal))
		{
			Error = $"Type {app.Name} to confirm removing it.";
		}
		else if (app.ServerId is not null)
		{
			// Jfri would lose track of what runs on the server: a leftover Compose proxy would still hold ports 80 and 443.
			Error = $"{app.Name} still runs on its server. Take it down first, or remove the server on the Connections page if it's gone.";
		}
		else if (await scheduler.BusyAsync(app.Id, ct))
		{
			Error = "A deployment for this app is queued or running. Wait for it to finish, then remove the app.";
		}
		if (Error is not null)
		{
			await LoadAsync(id, ct);
			return Page();
		}
		await apps.DeleteAsync(app, ct);
		TempData["Message"] = $"Removed {app.Name}.";
		return Redirect("/");
	}

	static Dictionary<string, string> ParseEnvironment(string? text)
	{
		var result = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var raw in (text ?? "").Split('\n'))
		{
			var line = raw.Trim();
			var eq = line.IndexOf('=');
			if (eq <= 0)
			{
				continue;
			}
			var key = line[..eq].Trim();
			if (key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.') && !char.IsAsciiDigit(key[0]))
			{
				result[key] = line[(eq + 1)..].Trim();
			}
		}
		return result;
	}

	/// <summary>What each level would cost this app, and which one Jfri recommends.</summary>
	async Task LoadTiersAsync(App app, IReadOnlyList<ProviderPricing> prices, List<Server> candidates, CancellationToken ct)
	{
		CurrentTier = Jfri.Core.Planning.Tiers.Of(Plan!);
		foreach (var tier in Jfri.Core.Planning.Tiers.All)
		{
			var plan = Planner.Plan(Profile, Jfri.Core.Planning.Tiers.With(Options, tier), app.Name);
			Server? shared = null;
			foreach (var server in candidates)
			{
				if (await ServerPlacement.ProblemAsync(db, app, plan, server, ct) is null)
				{
					shared = server;
					break;
				}
			}
			var blocked = Server is not null && !SameSetup(Plan!, plan) ? await BlockedAsync(app, tier, ct) : null;
			Tiers.Add(new TierChoice(tier, Jfri.Core.Planning.Tiers.Name(tier), Jfri.Core.Planning.Tiers.Describe(tier, Profile),
				CostEstimator.Estimate(plan, prices).FirstOrDefault(), shared, Jfri.Core.Planning.Tiers.Unavailable(tier, Profile), blocked));
		}
		(RecommendedTier, RecommendedReason) = Jfri.Core.Planning.Tiers.Recommend(Profile);
		// A higher level that costs no more (an existing server takes it for nothing, or prices tie) is the better deal.
		if (Server is null)
		{
			var baseline = Cost(Tiers[(int)RecommendedTier]);
			foreach (var choice in Tiers.Where(t => t.Tier > RecommendedTier && t.Unavailable is null))
			{
				if (Cost(choice) is { } cost && baseline is { } limit && cost <= limit)
				{
					RecommendedTier = choice.Tier;
					RecommendedReason = choice.SharedServer is not null
						? $"{choice.SharedServer.Name} already runs Kubernetes and can take it for nothing extra."
						: "it costs no more than the levels below it here.";
				}
			}
		}
	}

	/// <summary>Monthly cost of a level in USD for comparing: nothing on a shared server.</summary>
	static decimal? Cost(TierChoice choice) => choice.SharedServer is not null ? 0 : choice.Cheapest?.TotalUsd;

	async Task<bool> LoadAsync(int id, CancellationToken ct)
	{
		var app = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.Id == id, ct);
		if (app is null)
		{
			return false;
		}
		App = app;
		Profile = AppService.Profile(app);
		Options = AppService.Options(app);
		SecretNames = Options.SecretSettings.Order(StringComparer.Ordinal).ToList();
		Plan = AppService.Plan(app);
		Server = app.ServerId is null ? null : await db.Servers.AsNoTracking().FirstOrDefaultAsync(s => s.Id == app.ServerId, ct);
		if (Plan is not null)
		{
			var prices = await apps.PricesAsync(ct);
			Quotes = CostEstimator.Estimate(Plan, prices);
			var candidates = Server is not null ? []
				: await db.Servers.AsNoTracking().Where(s => s.Status == ServerStatus.Ready && s.Host != "" && s.Runtime != null && s.PrimaryServerId == null).OrderBy(s => s.Name).ToListAsync(ct);
			foreach (var server in candidates)
			{
				if (await ServerPlacement.ProblemAsync(db, app, Plan, server, ct) is null)
				{
					AvailableServers.Add(server);
				}
			}
			await LoadTiersAsync(app, prices, candidates, ct);
		}
		Deployments = await db.Deployments.AsNoTracking().Where(d => d.AppId == id).OrderByDescending(d => d.Id).Take(10).ToListAsync(ct);
		WebhookUrl = $"{Request.Scheme}://{Request.Host}/hooks/apps/{id}/deploy";
		WebhookSecret = apps.WebhookSecret(app);
		return true;
	}
}
