using Jfri.Core.Sources;
using Jfri.Web.Data;
using Jfri.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Jfri.Web.Pages;

public sealed class IndexModel(JfriDb db, AppService apps, Vault vault, GitHubClient github, ILogger<IndexModel> logger) : PageModel
{
	public sealed record AppRow(App App, string Summary, string Status);

	public List<AppRow> Apps { get; private set; } = [];

	[BindProperty]
	public string? RepoUrl { get; set; }

	[BindProperty]
	public string? Branch { get; set; }

	[BindProperty]
	public string? Token { get; set; }

	/// <summary>Repositories ticked in the GitHub list (their URLs).</summary>
	[BindProperty]
	public List<string> Selected { get; set; } = [];

	/// <summary>Whether a GitHub token is connected, so repositories can be picked from a list.</summary>
	public bool HasGitHub { get; private set; }
	/// <summary>The GitHub list; loaded only when asked for (?handler=GitHub).</summary>
	public IReadOnlyList<GitHubRepository>? GitHubRepositories { get; private set; }

	public string? Error { get; private set; }

	/// <summary>Per-repository results when several were added at once.</summary>
	public List<string> Problems { get; private set; } = [];
	public string? Added { get; private set; }

	public const int MaxRepositories = 10;

	public async Task OnGetAsync() => await LoadAsync();

	public async Task OnGetGitHubAsync(CancellationToken ct)
	{
		await LoadAsync();
		if (await GitHubTokenAsync(ct) is not { } token)
		{
			Error = "Connect GitHub first.";
			return;
		}
		try
		{
			var connected = (await db.Apps.AsNoTracking().Select(a => a.RepoUrl).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
			GitHubRepositories = (await github.ListAsync(token, ct)).Where(r => !connected.Contains(r.Url)).ToList();
		}
		catch (Exception ex) when (ex is GitHubApiException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
		{
			logger.LogWarning("Listing GitHub repositories failed: {Message}", ex.Message);
			Error = ex is GitHubApiException ? ex.Message : "GitHub didn't answer. Try again in a moment.";
		}
	}

	/// <summary>Saves a GitHub token (encrypted), then shows its repositories to pick from.</summary>
	public async Task<IActionResult> OnPostConnectGitHubAsync(string? gitHubToken, CancellationToken ct)
	{
		gitHubToken = gitHubToken?.Trim();
		if (string.IsNullOrEmpty(gitHubToken) || gitHubToken.Length < 20 || gitHubToken.Any(char.IsWhiteSpace))
		{
			Error = "Paste a GitHub token (it starts with github_pat_ or ghp_).";
			await LoadAsync();
			return Page();
		}
		db.Connections.RemoveRange(db.Connections.Where(c => c.Provider == GitHubClient.ConnectionId));
		db.Connections.Add(new Connection
		{
			Provider = GitHubClient.ConnectionId,
			Name = "GitHub",
			EncryptedToken = vault.Protect(gitHubToken),
			Hint = Vault.Hint(gitHubToken),
		});
		await db.SaveChangesAsync(ct);
		return Redirect("/?handler=GitHub");
	}

	/// <summary>
	/// Adds one repository, or several (one URL per line). A repository that's already here (same URL and
	/// branch) isn't added twice. One repository opens its page; several go back to the list.
	/// </summary>
	public async Task<IActionResult> OnPostConnectAsync(CancellationToken ct)
	{
		var picked = Selected.Select(u => u.Trim().TrimEnd('/')).Where(u => u.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var urls = (RepoUrl ?? "").Split(['\n', '\r', ' ', '\t', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Select(u => u.TrimEnd('/')).Concat(picked).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
		// Repositories picked from the GitHub list clone with the GitHub token (they may be private), unless another was given.
		var gitHubToken = picked.Count > 0 && string.IsNullOrWhiteSpace(Token) ? await GitHubTokenAsync(ct) : null;
		var branch = string.IsNullOrWhiteSpace(Branch) ? null : Branch.Trim();
		if (urls.Count == 0 || urls.Count > MaxRepositories)
		{
			Error = urls.Count == 0 ? "Paste a repository URL, or pick one from GitHub." : $"Add up to {MaxRepositories} repositories at a time.";
			await LoadAsync();
			return Page();
		}
		var added = new List<App>();
		foreach (var url in urls)
		{
			var existing = await db.Apps.AsNoTracking().FirstOrDefaultAsync(a => a.RepoUrl == url && a.Branch == branch, ct);
			if (existing is not null)
			{
				if (urls.Count == 1)
				{
					TempData["Message"] = $"{url} is already here as {existing.Name}.";
					return Redirect($"/apps/{existing.Id}");
				}
				Problems.Add($"{url}: already here as {existing.Name}.");
				continue;
			}
			var (app, error) = await apps.ConnectAsync(url, branch, picked.Contains(url) && OnGitHub(url) ? gitHubToken ?? Token : Token, ct);
			if (app is null)
			{
				Problems.Add(urls.Count == 1 ? error ?? "That repository couldn't be added." : $"{url}: {error}");
				continue;
			}
			added.Add(app);
		}
		if (urls.Count == 1 && added.Count == 1)
		{
			return Redirect($"/apps/{added[0].Id}");
		}
		if (Problems.Count == 0)
		{
			TempData["Message"] = $"Added {string.Join(", ", added.Select(a => a.Name))}. Open each to pick where it runs: apps can share a Kubernetes server.";
			return Redirect("/");
		}
		Added = added.Count == 0 ? null : $"Added {string.Join(", ", added.Select(a => a.Name))}. These weren't:";
		// Leave only what still needs fixing in the box.
		var done = added.Select(a => a.RepoUrl).ToHashSet(StringComparer.OrdinalIgnoreCase);
		RepoUrl = string.Join("\n", urls.Where(u => !done.Contains(u) && !picked.Contains(u)));
		if (urls.Count == 1)
		{
			Error = Problems[0];
			Problems.Clear();
		}
		await LoadAsync();
		return Page();
	}

	/// <summary>The GitHub token only ever goes to github.com, whatever the form says was picked.</summary>
	static bool OnGitHub(string url) =>
		Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase);

	async Task<string?> GitHubTokenAsync(CancellationToken ct) =>
		await db.Connections.AsNoTracking().Where(c => c.Provider == GitHubClient.ConnectionId).OrderByDescending(c => c.Id).Select(c => c.EncryptedToken).FirstOrDefaultAsync(ct) is { } encrypted
			? vault.Unprotect(encrypted)
			: null;

	async Task LoadAsync()
	{
		HasGitHub = await db.Connections.AnyAsync(c => c.Provider == GitHubClient.ConnectionId);
		var all = await db.Apps.AsNoTracking().OrderBy(a => a.Name).ToListAsync();
		var latest = await db.Deployments.AsNoTracking()
			.OrderByDescending(d => d.Id)
			.Select(d => new { d.AppId, d.Status })
			.Take(500)
			.ToListAsync();
		Apps = all.Select(a =>
		{
			var profile = AppService.Profile(a);
			var summary = profile.App is { } p ? $"{p.Framework} · {p.Stack} {p.RuntimeVersion}" : "not deployable yet";
			var status = latest.FirstOrDefault(d => d.AppId == a.Id)?.Status ?? "new";
			return new AppRow(a, summary, status);
		}).ToList();
	}
}
