using System.Net;
using System.Text.Json;
using Jfri.Core.Planning;
using Jfri.Core.Pricing;
using Jfri.Core.Providers;
using Jfri.Web.Data;
using Jfri.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Jfri.Web.Tests;

/// <summary>The infrastructure slider on the app page, and keeping provider backups in step with it.</summary>
public sealed class TierPageTests
{
	const string StaticProfile = """{"app":{"stack":"Static","framework":"Static site","port":8080}}""";
	const string DatabaseProfile = """{"app":{"stack":"Node","framework":"Express","runtimeVersion":"22","port":3000},"services":[{"kind":"PostgreSql","evidence":[{"file":".env.example","detail":"DATABASE_URL"}]}]}""";
	const string SqliteProfile = """{"app":{"stack":"Node","framework":"Express","runtimeVersion":"22","port":3000},"services":[{"kind":"Sqlite","evidence":[{"file":"package.json","detail":"better-sqlite3"}]}]}""";

	static Server NewServer(string name, string host, string? runtime) =>
		new() { Name = name, Provider = "ssh", Host = host, Runtime = runtime, EncryptedPrivateKey = "not-a-real-key", PublicKey = "ssh-ed25519 AAAA test" };

	static async Task<int> AddAppAsync(JfriFactory factory, string name, string profile, Tier tier, int? serverId = null)
	{
		using var scope = factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
		var app = new App
		{
			Name = name,
			RepoUrl = $"https://example.com/acme/{name}",
			ProfileJson = profile,
			OptionsJson = JsonSerializer.Serialize(Tiers.With(new PlanOptions(), tier), AppService.Json),
			EncryptedWebhookSecret = scope.ServiceProvider.GetRequiredService<Vault>().Protect(Vault.NewWebhookSecret()),
			ServerId = serverId,
		};
		db.Apps.Add(app);
		await db.SaveChangesAsync();
		return app.Id;
	}

	static Tier TierOf(JfriFactory factory, int appId)
	{
		using var scope = factory.Services.CreateScope();
		return Tiers.Of(AppService.Plan(scope.ServiceProvider.GetRequiredService<JfriDb>().Apps.Single(a => a.Id == appId))!);
	}

	[Fact]
	public async Task The_slider_shows_every_level_and_saves_the_one_picked()
	{
		using var factory = new JfriFactory();
		var client = await factory.SignedInAsync();
		var appId = await AddAppAsync(factory, "shop", DatabaseProfile, Tier.LowestCost);

		var page = await client.GetStringAsync($"/apps/{appId}");
		Assert.Contains("type=\"range\" name=\"Tier\" min=\"0\" max=\"3\"", page);
		foreach (var name in new[] { "Lowest cost", "Backed up", "Resilient", "High availability" })
		{
			Assert.Contains($"data-name=\"{name}\"", page);
		}
		// An app with a database is recommended off-machine backups; the slider starts where the app is.
		Assert.Contains("aria-valuetext=\"Lowest cost\"", page);
		Assert.Matches("data-name=\"Backed up\"[^>]*hidden[\\s\\S]*?recommended", page);
		Assert.DoesNotContain("name=\"ProviderBackups\"", page);
		Assert.DoesNotContain("name=\"Runtime\"", page);

		var form = await JfriFactory.FormAsync(client, $"/apps/{appId}");
		var saved = await client.PostAsync($"/apps/{appId}?handler=Tier", JfriFactory.Form(form, ("Tier", "2")));
		Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
		Assert.Equal(Tier.Resilient, TierOf(factory, appId));

		// Saving the other settings leaves the level alone.
		var options = await client.PostAsync($"/apps/{appId}?handler=Options", JfriFactory.Form(form, ("Domain", "shop.example.com"), ("DatabaseStorageGb", "20")));
		Assert.Equal(HttpStatusCode.Redirect, options.StatusCode);
		Assert.Equal(Tier.Resilient, TierOf(factory, appId));

		// Nonsense is ignored.
		await client.PostAsync($"/apps/{appId}?handler=Tier", JfriFactory.Form(form, ("Tier", "9")));
		Assert.Equal(Tier.Resilient, TierOf(factory, appId));
	}

	[Fact]
	public async Task A_deployed_app_changes_level_in_place_only_where_its_data_can_stay()
	{
		using var factory = new JfriFactory();
		var client = await factory.SignedInAsync();
		int serverId;
		using (var scope = factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
			var server = NewServer("small", "203.0.113.7", "Compose");
			db.Servers.Add(server);
			await db.SaveChangesAsync();
			serverId = server.Id;
		}
		var appId = await AddAppAsync(factory, "shop", DatabaseProfile, Tier.LowestCost, serverId);
		var sqliteId = await AddAppAsync(factory, "notes", SqliteProfile, Tier.Resilient);
		int strandedId;
		using (var scope = factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
			db.Deployments.Add(new Deployment { AppId = appId, ServerId = serverId, Status = DeploymentStatus.Succeeded });
			var spare = NewServer("spare", "203.0.113.20", null);
			db.Servers.Add(spare);
			await db.SaveChangesAsync();
			strandedId = await AddAppAsync(factory, "wiki", DatabaseProfile, Tier.LowestCost, spare.Id);
			db.Deployments.Add(new Deployment { AppId = strandedId, ServerId = spare.Id, Status = DeploymentStatus.Failed });
			await db.SaveChangesAsync();
		}
		var form = await JfriFactory.FormAsync(client, $"/apps/{appId}");

		// Lowest cost and Backed up share a setup: switching just changes the backups.
		var inPlace = await client.PostAsync($"/apps/{appId}?handler=Tier", JfriFactory.Form(form, ("Tier", "1")));
		Assert.Equal(HttpStatusCode.Redirect, inPlace.StatusCode);
		Assert.Equal(Tier.BackedUp, TierOf(factory, appId));

		// Anything else would need a new setup, and taking the app down deletes its database.
		var refused = await client.PostAsync($"/apps/{appId}?handler=Tier", JfriFactory.Form(form, ("Tier", "2")));
		Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
		Assert.Contains("deletes its database", await refused.Content.ReadAsStringAsync());
		Assert.Equal(Tier.BackedUp, TierOf(factory, appId));
		Assert.Contains("data-name=\"Resilient\" data-blocked=\"true\"", await client.GetStringAsync($"/apps/{appId}"));

		// A first deploy that never finished left a server but no data: the way out is removing that server.
		var stranded = await client.PostAsync($"/apps/{strandedId}?handler=Tier", JfriFactory.Form(form, ("Tier", "2")));
		Assert.Contains("never finished, so there&#x27;s no data there yet", await stranded.Content.ReadAsStringAsync());

		// Moving down keeps the provider's backups: turning them off would delete the copies.
		var down = await client.PostAsync($"/apps/{appId}?handler=Tier", JfriFactory.Form(form, ("Tier", "0")));
		Assert.Equal(HttpStatusCode.Redirect, down.StatusCode);
		Assert.Contains("backups stay on", await client.GetStringAsync($"/apps/{appId}"));
		Assert.Equal(Tier.LowestCost, TierOf(factory, appId));

		// SQLite can't spread over three servers.
		var sqlite = await client.PostAsync($"/apps/{sqliteId}?handler=Tier", JfriFactory.Form(form, ("Tier", "3")));
		Assert.Equal(HttpStatusCode.OK, sqlite.StatusCode);
		Assert.Contains("SQLite keeps its data in a file on one server", await sqlite.Content.ReadAsStringAsync());
		Assert.Equal(Tier.Resilient, TierOf(factory, sqliteId));
	}

	[Fact]
	public async Task A_kubernetes_server_jfri_already_runs_makes_resilient_the_better_deal()
	{
		using var factory = new JfriFactory();
		var client = await factory.SignedInAsync();
		using (var scope = factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
			db.Servers.Add(NewServer("cluster", "203.0.113.8", "Kubernetes"));
			await db.SaveChangesAsync();
		}
		var appId = await AddAppAsync(factory, "blog", StaticProfile, Tier.LowestCost);

		var page = await client.GetStringAsync($"/apps/{appId}");
		Assert.Contains("extra on cluster", page);
		Assert.Matches("data-name=\"Resilient\"[\\s\\S]*?recommended[\\s\\S]*?cluster already runs Kubernetes and can take it for nothing extra", page);
	}

	[Fact]
	public async Task A_new_server_gets_provider_backups_only_when_the_level_has_them()
	{
		using var factory = new JfriFactory();
		var client = await factory.SignedInAsync();
		var appId = await AddAppAsync(factory, "blog", StaticProfile, Tier.LowestCost);

		var form = await JfriFactory.FormAsync(client, $"/apps/{appId}/deploy?provider=digitalocean");
		Assert.DoesNotContain("name=\"Backups\"", await client.GetStringAsync($"/apps/{appId}/deploy?provider=digitalocean"));
		var queued = await client.PostAsync($"/apps/{appId}/deploy", JfriFactory.Form(form,
			("Mode", "new"), ("Provider", "digitalocean"), ("Size", "s-1vcpu-1gb"), ("Region", "nyc3"), ("Token", "a-digitalocean-token-long-enough"), ("Backups", "true")));
		Assert.Equal(HttpStatusCode.Redirect, queued.StatusCode);
		using var scope = factory.Services.CreateScope();
		var spec = JsonSerializer.Deserialize<NewServerSpec>(scope.ServiceProvider.GetRequiredService<JfriDb>().Deployments.Single().NewServerJson!)!;
		Assert.False(spec.Backups);
		Assert.Equal(1, spec.Nodes);
	}

	sealed class BackupProvider : IServerProvider
	{
		public ProviderInfo Info => ProviderCatalog.DigitalOcean;
		public List<string> Enabled { get; } = [];
		public HashSet<string> Refuse { get; } = [];

		public Task EnableBackupsAsync(string token, string id, CancellationToken ct)
		{
			if (Refuse.Contains(id))
			{
				throw new ProviderApiException("DigitalOcean API POST failed (422): backups are locked");
			}
			Enabled.Add(id);
			return Task.CompletedTask;
		}

		public Task<ProvisionedServer> CreateAsync(string token, CreateServerRequest request, CancellationToken ct) => throw new NotSupportedException();
		public Task<ProvisionedServer> GetAsync(string token, string id, CancellationToken ct) => throw new NotSupportedException();
		public Task DeleteAsync(string token, string id, CancellationToken ct) => throw new NotSupportedException();
	}

	[Fact]
	public async Task Provider_backups_are_turned_on_with_the_level_and_never_off()
	{
		using var factory = new JfriFactory();
		using var scope = factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
		var vault = scope.ServiceProvider.GetRequiredService<Vault>();
		var connection = new Connection { Provider = "digitalocean", Name = "DO", EncryptedToken = vault.Protect("do-token"), Hint = "oken" };
		db.Connections.Add(connection);
		await db.SaveChangesAsync();
		Server Droplet(string name, string id, bool? backups) => new()
		{
			Name = name,
			Provider = "digitalocean",
			ConnectionId = connection.Id,
			ProviderServerId = id,
			Host = "203.0.113.9",
			ProviderBackups = backups,
			EncryptedPrivateKey = "k",
			PublicKey = "p",
		};
		var solo = Droplet("solo", "11", false);
		var shared = Droplet("shared", "12", true);
		var lead = Droplet("lead", "13", false);
		db.Servers.AddRange(solo, shared, lead, NewServer("mine", "198.51.100.1", "Compose"));
		await db.SaveChangesAsync();
		var members = new[] { Droplet("second", "14", false), Droplet("third", "15", null) };
		foreach (var member in members)
		{
			member.PrimaryServerId = lead.Id;
		}
		db.Servers.AddRange(members);
		var app = new App { Name = "shop", RepoUrl = "https://example.com/acme/shop", ProfileJson = "{}", OptionsJson = "{}", EncryptedWebhookSecret = "unused", ServerId = solo.Id };
		var neighbour = new App { Name = "blog", RepoUrl = "https://example.com/acme/blog", ProfileJson = "{}", OptionsJson = "{}", EncryptedWebhookSecret = "unused", ServerId = shared.Id };
		db.Apps.AddRange(app, neighbour);
		await db.SaveChangesAsync();
		var provider = new BackupProvider();
		var log = new List<string>();
		var ct = CancellationToken.None;

		// Moving up to Backed up turns them on; running again changes nothing.
		await ServerProvisioner.SyncBackupsAsync(db, vault, [provider], solo, app, want: true, log.Add, ct);
		await ServerProvisioner.SyncBackupsAsync(db, vault, [provider], solo, app, want: true, log.Add, ct);
		Assert.Equal(["11"], provider.Enabled);
		Assert.True(solo.ProviderBackups);
		// Moving down leaves them on and says so: turning them off deletes the existing copies.
		await ServerProvisioner.SyncBackupsAsync(db, vault, [provider], solo, app, want: false, log.Add, ct);
		await ServerProvisioner.SyncBackupsAsync(db, vault, [provider], shared, neighbour, want: false, log.Add, ct);
		Assert.True(solo.ProviderBackups);
		Assert.True(shared.ProviderBackups);
		Assert.Contains(log, l => l.StartsWith("Note: DigitalOcean backups stay on for solo", StringComparison.Ordinal) && l.Contains("deletes the existing copies", StringComparison.Ordinal));
		// A cluster turns them on for every server; a refusal is a warning, not a failed deploy.
		provider.Refuse.Add("14");
		await ServerProvisioner.SyncBackupsAsync(db, vault, [provider], lead, app, want: true, log.Add, ct);
		Assert.Equal(["11", "13", "15"], provider.Enabled);
		Assert.Contains(log, l => l.StartsWith("Warning: couldn't turn on DigitalOcean backups for second", StringComparison.Ordinal) && l.Contains("console", StringComparison.Ordinal));
		Assert.False(members[0].ProviderBackups);
		// A server the user brought has no provider backups: the log says to copy the dumps off it.
		await ServerProvisioner.SyncBackupsAsync(db, vault, [provider], await db.Servers.SingleAsync(s => s.Name == "mine"), app, want: true, log.Add, ct);
		Assert.Equal(3, provider.Enabled.Count);
		Assert.Contains(log, l => l.StartsWith("Note: mine isn't a server Jfri created", StringComparison.Ordinal));
	}
}
