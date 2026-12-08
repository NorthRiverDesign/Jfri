using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Jfri.Core.Sources;

/// <summary>A repository the GitHub token can read.</summary>
public sealed record GitHubRepository(string FullName, string Url, bool Private, string? Description, string? Language, DateTimeOffset? PushedAt);

public sealed class GitHubApiException(string message) : Exception(message);

/// <summary>Lists the repositories a GitHub token can read, so they can be picked instead of pasted.</summary>
public sealed class GitHubClient(HttpClient http)
{
	public const string ConnectionId = "github";
	const int PageSize = 100;
	const int MaxPages = 3;

	/// <summary>Repositories the token can read (owned, collaborator, organization), most recently pushed first; archived ones are left out.</summary>
	public async Task<IReadOnlyList<GitHubRepository>> ListAsync(string token, CancellationToken ct)
	{
		var result = new List<GitHubRepository>();
		for (var page = 1; page <= MaxPages; page++)
		{
			using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/user/repos?per_page={PageSize}&sort=pushed&page={page}");
			request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
			request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
			request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
			if (request.Headers.UserAgent.Count == 0 && http.DefaultRequestHeaders.UserAgent.Count == 0)
			{
				request.Headers.UserAgent.ParseAdd("Jfri");
			}
			using var response = await http.SendAsync(request, ct);
			var text = await response.Content.ReadAsStringAsync(ct);
			if (!response.IsSuccessStatusCode)
			{
				throw new GitHubApiException(response.StatusCode == HttpStatusCode.Unauthorized
					? "GitHub didn't accept the token. Create a new one and connect again."
					: $"GitHub answered {(int)response.StatusCode}: {Message(text)}");
			}
			var items = JsonNode.Parse(text)?.AsArray() ?? [];
			foreach (var repo in items)
			{
				if (repo is null || repo["archived"]?.GetValue<bool>() == true || repo["html_url"]?.GetValue<string>() is not { } url || !url.StartsWith("https://", StringComparison.Ordinal))
				{
					continue;
				}
				result.Add(new GitHubRepository(
					repo["full_name"]?.GetValue<string>() ?? url,
					url,
					repo["private"]?.GetValue<bool>() == true,
					repo["description"]?.GetValue<string>(),
					repo["language"]?.GetValue<string>(),
					DateTimeOffset.TryParse(repo["pushed_at"]?.GetValue<string>(), out var pushed) ? pushed : null));
			}
			if (items.Count < PageSize)
			{
				break;
			}
		}
		return result;
	}

	static string Message(string body)
	{
		try
		{
			if (JsonNode.Parse(body)?["message"]?.GetValue<string>() is { } message)
			{
				return message;
			}
		}
		catch (System.Text.Json.JsonException)
		{
		}
		return body.Length > 200 ? body[..200] : body;
	}
}
