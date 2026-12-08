using System.Net;
using Jfri.Core.Analysis;
using Jfri.Core.Planning;
using Jfri.Core.Providers;
using Jfri.Core.Pricing;
using Jfri.Web.Data;
using Jfri.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Jfri.Web.Tests;

/// <summary>Running apps after the first deploy: rollbacks, taking apps down, sharing servers.</summary>
public sealed class OperationsTests
{
	static Server NewServer(string name, string host, string? runtime) =>
		new() { Name = name, Provider = "ssh", Host = host, Runtime = runtime, EncryptedPrivateKey = "not-a-real-key", PublicKey = "ssh-ed25519 AAAA test" };

	/// <summary>Pass the vault when the test opens the app's page (it shows the webhook secret).</summary>
	static App NewApp(string name, int? serverId, string? domain = null, Vault? vault = null) => new()
	{
		Name = name,
		RepoUrl = $"https://example.com/acme/{name}",
		ProfileJson = "{}",
		OptionsJson = domain is null ? "{}" : $$"""{"domain":"{{domain}}"}""",
		EncryptedWebhookSecret = vault?.Protect(Vault.NewWebhookSecret()) ?? "unused",
		ServerId = serverId,
	};

	static DeploymentPlan Plan(string appName, RuntimeKind runtime, string? domain = null) => new()
	{
		AppName = appName,
		Runtime = runtime,
		Domain = domain,
		App = new AppProfile { Stack = Stack.Static, Framework = "Static site" },
		Backups = new BackupPlan(),
		Resources = new ResourceEstimate(1, 1024, 10, 512),
	};

	const string StaticProfile = """{"app":{"stack":"Static","framework":"Static site","port":8080}}""";

	[Fact]
	public async Task A_deployed_app_never_gets_a_second_server()
	{
		using var factory = new JfriFactory();
		var client = await factory.SignedInAsync();
		int appId, boxId, otherId;
		using (var scope = factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
			var box = NewServer("box", "203.0.113.7", "Kubernetes");
			var other = NewServer("other", "203.0.113.8", "Kubernetes");
			db.Servers.AddRange(box, other);
			await db.SaveChangesAsync();
			var app = NewApp("shop", box.Id, vault: scope.ServiceProvider.GetRequiredService<Vault>());
			app.ProfileJson = StaticProfile;
			db.Apps.Add(app);
			await db.SaveChangesAsync();
			(appId, boxId, otherId) = (app.Id, box.Id, other.Id);
		}

		// Its page offers redeploying, not buying a server.
		Assert.DoesNotContain("/deploy?provider=", await client.GetStringAsync($"/apps/{appId}"));
		var form = await JfriFactory.FormAsync(client, $"/apps/{appId}/deploy");
		(string, string)[][] attempts =
		[
			[("Mode", "new"), ("Provider", "hetzner"), ("Size", "cpx22"), ("Region", "nbg1"), ("Token", "a-hetzner-token-long-enough")],
			[("Mode", "existing"), ("ServerId", otherId.ToString())],
		];
		foreach (var fields in attempts)
		{
			var refused = await client.PostAsync($"/apps/{appId}/deploy", JfriFactory.Form(form, fields));
			Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
			Assert.Contains("already runs on box", await refused.Content.ReadAsStringAsync());
		}
		int runningId;
		using (var scope = factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
			Assert.Empty(db.Deployments);
			Assert.Empty(db.Connections);
			var running = new Deployment { AppId = appId, ServerId = boxId, Status = DeploymentStatus.Running };
			db.Deployments.Add(running);
			await db.SaveChangesAsync();
			runningId = running.Id;
		}

		// A double click while it deploys shows the run in progress instead of queueing another.
		var again = await client.PostAsync($"/apps/{appId}/deploy", JfriFactory.Form(form, ("Mode", "existing"), ("ServerId", boxId.ToString())));
		Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
		Assert.Equal($"/deployments/{runningId}", again.Headers.Location!.OriginalString);
		using var check = factory.Services.CreateScope();
		Assert.Single(check.ServiceProvider.GetRequiredService<JfriDb>().Deployments);
	}

	[Fact]
	public async Task The_worker_deploys_to_the_server_an_app_already_has_and_never_moves_it()
	{
		using var factory = new JfriFactory();
		using var scope = factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
		var box = NewServer("box", "203.0.113.7", "Kubernetes");
		var other = NewServer("other", "203.0.113.8", "Kubernetes");
		var broken = NewServer("broken", "", null);
		broken.Status = ServerStatus.Failed;
		db.Servers.AddRange(box, other, broken);
		await db.SaveChangesAsync();
		var deployed = NewApp("shop", box.Id);
		var fresh = NewApp("blog", null);
		var stuck = NewApp("wiki", broken.Id);
		db.Apps.AddRange(deployed, fresh, stuck);
		await db.SaveChangesAsync();
		const string buy = """{"Provider":"hetzner","ConnectionId":1,"Region":"nbg1","Size":"cpx22","Backups":true}""";
		var ct = CancellationToken.None;

		// A second "create a server" for a deployed app (double click, retry) reuses its server.
		var reused = await ServerPlacement.ExistingTargetAsync(db, deployed, new Deployment { AppId = deployed.Id, NewServerJson = buy }, ct);
		Assert.Equal((box.Id, true), (reused!.Value.Server.Id, reused.Value.Reused));
		Assert.Equal(box.Id, (await ServerPlacement.ExistingTargetAsync(db, deployed, new Deployment { AppId = deployed.Id, ServerId = box.Id }, ct))!.Value.Server.Id);
		// Moving it would leave its database behind.
		var move = await Assert.ThrowsAsync<Jfri.Core.Execution.DeploymentFailedException>(() => ServerPlacement.ExistingTargetAsync(db, deployed, new Deployment { AppId = deployed.Id, ServerId = other.Id }, ct));
		Assert.Contains("doesn't move apps between servers", move.Message);
		// Only an app without a server gets a new one.
		Assert.Null(await ServerPlacement.ExistingTargetAsync(db, fresh, new Deployment { AppId = fresh.Id, NewServerJson = buy }, ct));
		Assert.Equal(other.Id, (await ServerPlacement.ExistingTargetAsync(db, fresh, new Deployment { AppId = fresh.Id, ServerId = other.Id }, ct))!.Value.Server.Id);
		await Assert.ThrowsAsync<Jfri.Core.Execution.DeploymentFailedException>(() => ServerPlacement.ExistingTargetAsync(db, stuck, new Deployment { AppId = stuck.Id, NewServerJson = buy }, ct));
	}

	[Fact]
	public async Task A_new_app_is_offered_the_servers_it_can_share_and_a_checklist_while_it_deploys()
	{
		using var factory = new JfriFactory();
		var client = await factory.SignedInAsync();
		int appId, deploymentId;
		using (var scope = factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
			var shared = NewServer("cluster", "203.0.113.8", "Kubernetes");
			var compose = NewServer("small", "203.0.113.9", "Compose");
			db.Servers.AddRange(shared, compose);
			await db.SaveChangesAsync();
			db.Apps.Add(NewApp("blog", compose.Id));
			var app = NewApp("shop", null, vault: scope.ServiceProvider.GetRequiredService<Vault>());
			app.ProfileJson = StaticProfile;
			db.Apps.Add(app);
			await db.SaveChangesAsync();
			var deployment = new Deployment { AppId = app.Id, NewServerJson = """{"Provider":"hetzner","ConnectionId":1,"Region":"nbg1","Size":"cpx22","Backups":true}""", Status = DeploymentStatus.Failed };
			db.Deployments.Add(deployment);
			await db.SaveChangesAsync();
			(appId, deploymentId) = (app.Id, deployment.Id);
		}

		var page = await client.GetStringAsync($"/apps/{appId}");
		Assert.Contains("Deploy on cluster", page);
		Assert.DoesNotContain("Deploy on small", page);
		var progress = await client.GetStringAsync($"/deployments/{deploymentId}");
		Assert.Contains("Create a server on Hetzner Cloud", progress);
		Assert.Contains("data-match=\"Creating server|Using server\"", progress);
		Assert.Contains("Secure the server and install Kubernetes", progress);
	}

	[Fact]
	public async Task Several_repositories_can_be_added_at_once_and_none_twice()
	{
		using var factory = new JfriFactory();
		var client = await factory.SignedInAsync();
		int appId;
		using (var scope = factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
			var app = NewApp("shop", null);
			db.Apps.Add(app);
			await db.SaveChangesAsync();
			appId = app.Id;
		}
		var form = await JfriFactory.FormAsync(client, "/");

		// Adding a repository that's already here opens it rather than adding it again.
		var again = await client.PostAsync("/?handler=Connect", JfriFactory.Form(form, ("RepoUrl", " https://example.com/acme/shop/ ")));
		Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
		Assert.Equal($"/apps/{appId}", again.Headers.Location!.OriginalString);

		// Each repository in a list gets its own answer, and bad URLs never reach git.
		var several = await client.PostAsync("/?handler=Connect", JfriFactory.Form(form, ("RepoUrl", "https://example.com/acme/shop\nfile:///etc\r\nhttp://example.com/acme/blog")));
		Assert.Equal(HttpStatusCode.OK, several.StatusCode);
		var html = await several.Content.ReadAsStringAsync();
		Assert.Contains("https://example.com/acme/shop: already here as shop.", html);
		Assert.Contains("file:///etc: ", html);
		Assert.Contains("http://example.com/acme/blog: ", html);
		Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(factory.DataDir, "workspaces")));
		using var check = factory.Services.CreateScope();
		Assert.Single(check.ServiceProvider.GetRequiredService<JfriDb>().Apps);
	}

	/// <summary>A provider that answers at once: servers get 203.0.113.N, the load balancer 198.51.100.7.</summary>
	sealed class FakeProvider(ProviderInfo info) : IServerProvider, ILoadBalancerProvider
	{
		public ProviderInfo Info => info;
		public List<string> Created { get; } = [];
		public List<IReadOnlyList<string>> Balanced { get; } = [];

		public Task<ProvisionedServer> CreateAsync(string token, CreateServerRequest request, CancellationToken ct)
		{
			Created.Add(request.Name);
			return Task.FromResult(new ProvisionedServer(Created.Count.ToString(), null, false));
		}

		public Task<ProvisionedServer> GetAsync(string token, string id, CancellationToken ct) => Task.FromResult(new ProvisionedServer(id, $"203.0.113.{id}", true));

		public Task DeleteAsync(string token, string id, CancellationToken ct) => Task.CompletedTask;

		public Task EnableBackupsAsync(string token, string id, CancellationToken ct) => Task.CompletedTask;

		public Task<ProvisionedLoadBalancer> CreateLoadBalancerAsync(string token, string name, string region, IReadOnlyList<string> serverIds, CancellationToken ct)
		{
			Balanced.Add(serverIds);
			return Task.FromResult(new ProvisionedLoadBalancer("lb-1", null, false));
		}

		public Task<ProvisionedLoadBalancer> GetLoadBalancerAsync(string token, string id, CancellationToken ct) => Task.FromResult(new ProvisionedLoadBalancer(id, "198.51.100.7", true));

		public Task DeleteLoadBalancerAsync(string token, string id, CancellationToken ct) => Task.CompletedTask;
	}

	[Fact]
	public async Task A_cluster_is_three_recorded_servers_behind_a_load_balancer()
	{
		using var factory = new JfriFactory();
		using var scope = factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
		var vault = scope.ServiceProvider.GetRequiredService<Vault>();
		var connection = new Connection { Provider = "digitalocean", Name = "DO", EncryptedToken = vault.Protect("do-token"), Hint = "oken" };
		var app = NewApp("shop", null);
		db.AddRange(connection, app);
		await db.SaveChangesAsync();
		var deployment = new Deployment { AppId = app.Id };
		db.Deployments.Add(deployment);
		await db.SaveChangesAsync();
		var provider = new FakeProvider(ProviderCatalog.DigitalOcean);
		var log = new List<string>();

		var primary = await ServerProvisioner.CreateAsync(db, vault, provider, connection, new NewServerSpec("digitalocean", connection.Id, "nyc3", "s-2vcpu-4gb", true, Nodes: 3), app, deployment, log.Add, TimeSpan.Zero, CancellationToken.None);

		var servers = await db.Servers.OrderBy(s => s.Id).ToListAsync();
		Assert.Equal(3, servers.Count);
		Assert.All(servers, s => Assert.Equal(ServerStatus.Ready, s.Status));
		Assert.Equal((3, "lb-1", "198.51.100.7"), (primary.Nodes, primary.LoadBalancerId, primary.LoadBalancerIp));
		Assert.Equal("198.51.100.7", primary.PublicAddress);
		Assert.All(servers.Skip(1), s => Assert.Equal(primary.Id, s.PrimaryServerId));
		Assert.Equal(["1", "2", "3"], Assert.Single(provider.Balanced));
		Assert.Equal((primary.Id, primary.Id), (app.ServerId!.Value, deployment.ServerId!.Value));
		// The join token is generated, kept encrypted, and only the first server has it.
		var token = vault.Unprotect(primary.EncryptedClusterToken!);
		Assert.Matches("^[A-Za-z0-9]{48}$", token);
		Assert.DoesNotContain(token, primary.EncryptedClusterToken);
		Assert.All(servers.Skip(1), s => Assert.Null(s.EncryptedClusterToken));
		Assert.StartsWith($"==> {Jfri.Core.Execution.DeploymentSteps.CreatingServer} ", log[0]);

		// The cluster takes cluster apps only, and apps go to its first server.
		var single = Plan("blog", RuntimeKind.Kubernetes);
		var clustered = new DeploymentPlan { AppName = "blog", Runtime = RuntimeKind.Kubernetes, Nodes = 3, App = single.App, Backups = new BackupPlan(), Resources = single.Resources };
		var blog = NewApp("blog", null);
		db.Apps.Add(blog);
		await db.SaveChangesAsync();
		Assert.Contains("set this app to run on 3 servers", await ServerPlacement.ProblemAsync(db, blog, single, primary, CancellationToken.None));
		Assert.Null(await ServerPlacement.ProblemAsync(db, blog, clustered, primary, CancellationToken.None));
		Assert.Contains("one of a cluster's servers", await ServerPlacement.ProblemAsync(db, blog, clustered, servers[1], CancellationToken.None));
		Assert.Contains("is a single server", await ServerPlacement.ProblemAsync(db, blog, clustered, NewServer("solo", "203.0.113.50", null), CancellationToken.None));
	}

	[Fact]
	public async Task Providers_without_a_load_balancer_never_start_buying_a_cluster()
	{
		using var factory = new JfriFactory();
		using var scope = factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
		var vault = scope.ServiceProvider.GetRequiredService<Vault>();
		var connection = new Connection { Provider = "vultr", Name = "Vultr", EncryptedToken = vault.Protect("v-token"), Hint = "oken" };
		var app = NewApp("shop", null);
		db.AddRange(connection, app);
		await db.SaveChangesAsync();
		var provider = new FakeProvider(ProviderCatalog.Vultr);

		await Assert.ThrowsAsync<Jfri.Core.Execution.DeploymentFailedException>(() => ServerProvisioner.CreateAsync(db, vault, provider, connection, new NewServerSpec("vultr", connection.Id, "ewr", "vc2-2c-4gb", false, Nodes: 3), app, new Deployment { AppId = app.Id }, _ => { }, TimeSpan.Zero, CancellationToken.None));

		Assert.Empty(provider.Created);
		Assert.Empty(db.Servers);
	}

	[Fact]
	public async Task A_cluster_is_removed_as_a_whole()
	{
		using var factory = new JfriFactory();
		var client = await factory.SignedInAsync();
		int primaryId, memberId;
		using (var scope = factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
			var primary = NewServer("lead", "203.0.113.1", "Kubernetes");
			primary.Nodes = 3;
			primary.LoadBalancerIp = "198.51.100.7";
			db.Servers.Add(primary);
			await db.SaveChangesAsync();
			var members = new[] { NewServer("second", "203.0.113.2", null), NewServer("third", "203.0.113.3", null) };
			foreach (var member in members)
			{
				member.PrimaryServerId = primary.Id;
			}
			db.Servers.AddRange(members);
			await db.SaveChangesAsync();
			(primaryId, memberId) = (primary.Id, members[0].Id);
		}
		var form = await JfriFactory.FormAsync(client, "/connections");

		var refused = await client.PostAsync("/connections?handler=DeleteServer", JfriFactory.Form(form, ("id", memberId.ToString())));
		Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
		Assert.Contains("Remove lead to remove the whole cluster", await refused.Content.ReadAsStringAsync());

		var removed = await client.PostAsync("/connections?handler=DeleteServer", JfriFactory.Form(form, ("id", primaryId.ToString())));
		Assert.Equal(HttpStatusCode.Redirect, removed.StatusCode);
		using var check = factory.Services.CreateScope();
		Assert.Empty(check.ServiceProvider.GetRequiredService<JfriDb>().Servers);
	}

	[Fact]
	public async Task Apps_that_would_clash_on_a_server_are_kept_apart()
	{
		using var factory = new JfriFactory();
		using var scope = factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
		var compose = NewServer("small", "203.0.113.7", "Compose");
		var k8s = NewServer("cluster", "203.0.113.8", "Kubernetes");
		var named = NewServer("named", "box.example.net", "Kubernetes");
		db.Servers.AddRange(compose, k8s, named);
		await db.SaveChangesAsync();
		db.Apps.AddRange(NewApp("blog", compose.Id), NewApp("shop", k8s.Id), NewApp("wiki", named.Id));
		await db.SaveChangesAsync();
		var newcomer = NewApp("crm", null);
		db.Apps.Add(newcomer);
		await db.SaveChangesAsync();
		var ct = CancellationToken.None;

		// Compose: Caddy owns 80/443, so one app per server.
		Assert.Contains("A Compose server runs one app", await ServerPlacement.ProblemAsync(db, newcomer, Plan("crm", RuntimeKind.Compose), compose, ct));
		Assert.Contains("already runs Compose", await ServerPlacement.ProblemAsync(db, newcomer, Plan("crm", RuntimeKind.Kubernetes), compose, ct));
		// Kubernetes on an IP: each app gets its own <app>.<ip>.sslip.io address.
		Assert.Null(await ServerPlacement.ProblemAsync(db, newcomer, Plan("crm", RuntimeKind.Kubernetes), k8s, ct));
		// A server added by hostname has one address: the second app needs a domain.
		Assert.Contains("Give this app its own domain", await ServerPlacement.ProblemAsync(db, newcomer, Plan("crm", RuntimeKind.Kubernetes), named, ct));
		Assert.Null(await ServerPlacement.ProblemAsync(db, newcomer, Plan("crm", RuntimeKind.Kubernetes, "crm.example.com"), named, ct));
		// An app never clashes with itself on redeploy.
		var blog = await db.Apps.SingleAsync(a => a.Name == "blog");
		Assert.Null(await ServerPlacement.ProblemAsync(db, blog, Plan("blog", RuntimeKind.Compose), compose, ct));
	}

	[Fact]
	public async Task Removing_an_app_needs_its_name_and_waits_for_running_deployments()
	{
		using var factory = new JfriFactory();
		var client = await factory.SignedInAsync();
		int appId;
		using (var scope = factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
			var app = NewApp("shop", null, vault: scope.ServiceProvider.GetRequiredService<Vault>());
			db.Apps.Add(app);
			await db.SaveChangesAsync();
			appId = app.Id;
		}
		bool Exists()
		{
			using var scope = factory.Services.CreateScope();
			return scope.ServiceProvider.GetRequiredService<JfriDb>().Apps.Any(a => a.Id == appId);
		}

		var form = await JfriFactory.FormAsync(client, $"/apps/{appId}");
		var wrong = await client.PostAsync($"/apps/{appId}?handler=Delete", JfriFactory.Form(form, ("ConfirmName", "shp")));
		Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
		Assert.Contains("Type shop to confirm", await wrong.Content.ReadAsStringAsync());
		Assert.True(Exists());

		using (var scope = factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
			db.Deployments.Add(new Deployment { AppId = appId, Status = DeploymentStatus.Running });
			await db.SaveChangesAsync();
		}
		var busy = await client.PostAsync($"/apps/{appId}?handler=Delete", JfriFactory.Form(form, ("ConfirmName", "shop")));
		Assert.Equal(HttpStatusCode.OK, busy.StatusCode);
		Assert.Contains("queued or running", await busy.Content.ReadAsStringAsync());
		Assert.True(Exists());

		using (var scope = factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
			await db.Deployments.Where(d => d.AppId == appId).ExecuteUpdateAsync(u => u.SetProperty(d => d.Status, DeploymentStatus.Failed));
		}
		var right = await client.PostAsync($"/apps/{appId}?handler=Delete", JfriFactory.Form(form, ("ConfirmName", "shop")));
		Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
		Assert.False(Exists());
	}

	[Fact]
	public async Task Taking_an_app_down_needs_its_name_and_queues_a_teardown()
	{
		using var factory = new JfriFactory();
		var client = await factory.SignedInAsync();
		int appId;
		int serverId;
		using (var scope = factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
			var server = NewServer("box", "203.0.113.7", "Kubernetes");
			db.Servers.Add(server);
			await db.SaveChangesAsync();
			var app = NewApp("shop", server.Id, vault: scope.ServiceProvider.GetRequiredService<Vault>());
			db.Apps.Add(app);
			await db.SaveChangesAsync();
			(appId, serverId) = (app.Id, server.Id);
		}

		var page = await client.GetStringAsync($"/apps/{appId}");
		Assert.Contains("Take down from box", page);
		Assert.DoesNotContain("Remove app from Jfri", page);
		var form = await JfriFactory.FormAsync(client, $"/apps/{appId}");
		// Removing a deployed app would leave it running where Jfri can't see it.
		var remove = await client.PostAsync($"/apps/{appId}?handler=Delete", JfriFactory.Form(form, ("ConfirmName", "shop")));
		Assert.Equal(HttpStatusCode.OK, remove.StatusCode);
		Assert.Contains("Take it down first", await remove.Content.ReadAsStringAsync());
		var wrong = await client.PostAsync($"/apps/{appId}?handler=TakeDown", JfriFactory.Form(form, ("ConfirmName", "")));
		Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);

		var right = await client.PostAsync($"/apps/{appId}?handler=TakeDown", JfriFactory.Form(form, ("ConfirmName", "shop")));
		Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
		Assert.StartsWith("/deployments/", right.Headers.Location!.OriginalString);
		using var check = factory.Services.CreateScope();
		var teardown = await check.ServiceProvider.GetRequiredService<JfriDb>().Deployments.SingleAsync(d => d.AppId == appId);
		Assert.Equal(DeploymentKind.Teardown, teardown.Kind);
		Assert.Equal(serverId, teardown.ServerId);
	}

	[Fact]
	public async Task Only_earlier_builds_on_the_current_server_can_be_rolled_back_to()
	{
		using var factory = new JfriFactory();
		var client = await factory.SignedInAsync();
		using var scope = factory.Services.CreateScope();
		var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
		var scheduler = scope.ServiceProvider.GetRequiredService<DeploymentScheduler>();
		var server = NewServer("box", "203.0.113.7", "Kubernetes");
		var oldServer = NewServer("old", "203.0.113.9", "Kubernetes");
		db.Servers.AddRange(server, oldServer);
		await db.SaveChangesAsync();
		var app = NewApp("shop", server.Id);
		db.Apps.Add(app);
		await db.SaveChangesAsync();
		Deployment Done(string revision, int serverId, string status = DeploymentStatus.Succeeded) =>
			new() { AppId = app.Id, ServerId = serverId, Status = status, Revision = revision, Commit = "abc", PlanJson = "{}" };
		var elsewhere = Done("r0", oldServer.Id);
		var earlier = Done("r1", server.Id);
		var failed = Done("r2", server.Id, DeploymentStatus.Failed);
		var live = Done("r3", server.Id);
		db.Deployments.AddRange(elsewhere, earlier, failed, live);
		await db.SaveChangesAsync();
		var ct = CancellationToken.None;

		Assert.True(await scheduler.CanRollBackToAsync(app, earlier, ct));
		Assert.False(await scheduler.CanRollBackToAsync(app, live, ct));
		Assert.False(await scheduler.CanRollBackToAsync(app, failed, ct));
		Assert.False(await scheduler.CanRollBackToAsync(app, elsewhere, ct));
		Assert.Contains("Roll back to this build", await client.GetStringAsync($"/deployments/{earlier.Id}"));
		Assert.DoesNotContain("Roll back to this build", await client.GetStringAsync($"/deployments/{live.Id}"));

		var form = await JfriFactory.FormAsync(client, $"/deployments/{earlier.Id}");
		var response = await client.PostAsync($"/deployments/{earlier.Id}?handler=Rollback", JfriFactory.Form(form));
		Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
		var rollback = await db.Deployments.AsNoTracking().SingleAsync(d => d.Kind == DeploymentKind.Rollback);
		Assert.Equal($"/deployments/{rollback.Id}", response.Headers.Location!.OriginalString);
		Assert.Equal(("r1", server.Id, "{}"), (rollback.Revision, rollback.ServerId, rollback.PlanJson));

		// Taking the app down deletes its images, so nothing before it can come back.
		db.Deployments.Add(new Deployment { AppId = app.Id, ServerId = server.Id, Kind = DeploymentKind.Teardown, Status = DeploymentStatus.Succeeded });
		await db.SaveChangesAsync();
		Assert.False(await scheduler.CanRollBackToAsync(app, earlier, ct));
	}

	[Fact]
	public async Task Secret_settings_are_encrypted_never_shown_and_reach_the_plan()
	{
		using var factory = new JfriFactory();
		var client = await factory.SignedInAsync();
		int appId;
		using (var scope = factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
			var app = NewApp("shop", null, vault: scope.ServiceProvider.GetRequiredService<Vault>());
			app.ProfileJson = """{"app":{"stack":"Static","framework":"Static site","port":8080},"environment":[{"key":"STRIPE_SECRET"},{"key":"MAILGUN_KEY"}]}""";
			app.OptionsJson = """{"extraEnvironment":{"STRIPE_SECRET":"was-plain"}}""";
			db.Apps.Add(app);
			await db.SaveChangesAsync();
			appId = app.Id;
		}
		const string value = "sk_live_51HxTopSecretValue";
		var form = await JfriFactory.FormAsync(client, $"/apps/{appId}");
		// Settings the app reads but nobody set are offered as names.
		Assert.Contains("<option value=\"MAILGUN_KEY\">", await client.GetStringAsync($"/apps/{appId}"));

		foreach (var (name, expected) in new[] { ("DB_PASSWORD", "can&#x27;t be replaced"), ("stripe_secret", "capital letters"), ("STRIPE_SECRET", "Enter a value") })
		{
			var refused = await client.PostAsync($"/apps/{appId}?handler=SetSecret", JfriFactory.Form(form, ("Name", name), ("Value", name == "STRIPE_SECRET" ? "  " : value)));
			Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
			Assert.Contains(expected, await refused.Content.ReadAsStringAsync());
		}

		var saved = await client.PostAsync($"/apps/{appId}?handler=SetSecret", JfriFactory.Form(form, ("Name", "STRIPE_SECRET"), ("Value", $" {value} ")));
		Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
		var page = await client.GetStringAsync($"/apps/{appId}");
		Assert.Contains("<code>STRIPE_SECRET</code>", page);
		Assert.DoesNotContain(value, page);
		Assert.DoesNotContain(value, await client.GetStringAsync($"/apps/{appId}/files"));
		using (var scope = factory.Services.CreateScope())
		{
			var db = scope.ServiceProvider.GetRequiredService<JfriDb>();
			var vault = scope.ServiceProvider.GetRequiredService<Vault>();
			var app = await db.Apps.SingleAsync(a => a.Id == appId);
			Assert.DoesNotContain(value, app.EncryptedUserSecrets);
			Assert.DoesNotContain(value, app.OptionsJson);
			Assert.Equal(value, vault.UnprotectMap(app.EncryptedUserSecrets)["STRIPE_SECRET"]);
			var options = AppService.Options(app);
			Assert.Equal(["STRIPE_SECRET"], options.SecretSettings);
			Assert.False(options.ExtraEnvironment.ContainsKey("STRIPE_SECRET"));
			Assert.Equal("{{secret:STRIPE_SECRET}}", AppService.Plan(app)!.Environment.Single(e => e.Key == "STRIPE_SECRET").Value);
		}

		var removed = await client.PostAsync($"/apps/{appId}?handler=RemoveSecret", JfriFactory.Form(form, ("Name", "STRIPE_SECRET")));
		Assert.Equal(HttpStatusCode.Redirect, removed.StatusCode);
		using (var scope = factory.Services.CreateScope())
		{
			var app = await scope.ServiceProvider.GetRequiredService<JfriDb>().Apps.SingleAsync(a => a.Id == appId);
			Assert.Null(app.EncryptedUserSecrets);
			Assert.Empty(AppService.Options(app).SecretSettings);
		}
	}
}
