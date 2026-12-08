using System.Text.Json;
using Jfri.Core.Execution;
using Jfri.Core.Planning;
using Jfri.Core.Pricing;
using Jfri.Web.Data;
using Jfri.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Jfri.Web.Pages.Deployments;

public sealed class DetailsModel(JfriDb db, DeploymentScheduler scheduler) : PageModel
{
	public Deployment Deployment { get; private set; } = null!;
	public App App { get; private set; } = null!;
	/// <summary>This build is still on the app's server and isn't the live one.</summary>
	public bool CanRollBack { get; private set; }
	/// <summary>The checklist the page shows; the script ticks steps off as their log lines arrive.</summary>
	public IReadOnlyList<DeploymentStep> Steps { get; private set; } = [];
	/// <summary>Runs (of any app) queued or running before this one: Jfri runs one at a time.</summary>
	public int Ahead { get; private set; }

	public async Task<IActionResult> OnGetAsync(int id, CancellationToken ct)
	{
		var deployment = await db.Deployments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
		if (deployment is null)
		{
			return NotFound();
		}
		Deployment = deployment;
		App = await db.Apps.AsNoTracking().FirstAsync(a => a.Id == deployment.AppId, ct);
		CanRollBack = await scheduler.CanRollBackToAsync(App, deployment, ct);
		Steps = deployment.Kind switch
		{
			DeploymentKind.Rollback => DeploymentSteps.Rollback,
			DeploymentKind.Teardown => DeploymentSteps.Teardown,
			_ => DeploymentSteps.Deploy(NewServerProvider(deployment), AppService.Options(App).Runtime == RuntimeKind.Kubernetes ? "Kubernetes" : "Docker", AppService.Plan(App)?.Nodes ?? 1),
		};
		if (deployment.Status == DeploymentStatus.Queued)
		{
			Ahead = await db.Deployments.CountAsync(d => d.Id < id && (d.Status == DeploymentStatus.Queued || d.Status == DeploymentStatus.Running), ct);
		}
		return Page();
	}

	static string? NewServerProvider(Deployment deployment)
	{
		if (deployment.NewServerJson is null)
		{
			return null;
		}
		var spec = JsonSerializer.Deserialize<NewServerSpec>(deployment.NewServerJson);
		return spec is null ? null : ProviderCatalog.Find(spec.Provider)?.Name ?? spec.Provider;
	}

	public async Task<IActionResult> OnPostRollbackAsync(int id, CancellationToken ct)
	{
		var deployment = await db.Deployments.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id, ct);
		if (deployment is null)
		{
			return NotFound();
		}
		var app = await db.Apps.AsNoTracking().FirstAsync(a => a.Id == deployment.AppId, ct);
		if (!await scheduler.CanRollBackToAsync(app, deployment, ct))
		{
			TempData["Message"] = "That build can't be put back: it isn't on the app's current server, or it's already live.";
			return Redirect($"/deployments/{id}");
		}
		var rollback = await scheduler.QueueRollbackAsync(deployment, ct);
		return Redirect($"/deployments/{rollback.Id}");
	}
}
