namespace Jfri.Core.Execution;

/// <summary>A step of a run as the deployment page shows it. A log line "==> X" starts the step when X starts with one of <see cref="Matches"/>.</summary>
public sealed record DeploymentStep(string Label, IReadOnlyList<string> Matches);

/// <summary>
/// The top-level steps of each kind of run, in order. The engine and the worker log "==> " lines that
/// start with these titles, and the deployment page turns them into a checklist, so they're kept here
/// in one place.
/// </summary>
public static class DeploymentSteps
{
	public const string Fetching = "Fetching";
	public const string CreatingServer = "Creating server";
	public const string UsingServer = "Using server";
	public const string Connecting = "Connecting to";
	public const string Preparing = "Preparing the server";
	public const string UploadingSource = "Uploading the source";
	public const string UploadingConfiguration = "Uploading the configuration";
	public const string Building = "Building and releasing";
	public const string Verifying = "Checking the app answers over HTTPS";
	public const string RollingBack = "Rolling back to";
	public const string CheckingImage = "Checking the earlier build is still on the server";
	public const string Releasing = "Releasing";
	public const string Removing = "Removing";

	/// <param name="newServer">Where a new server gets created, the provider's name; null for an existing server.</param>
	/// <param name="nodes">Servers in a cluster (one for a single server).</param>
	public static IReadOnlyList<DeploymentStep> Deploy(string? newServer, string? runtime, int nodes = 1) =>
	[
		new("Get the code and plan the deployment", [Fetching]),
		new(newServer is null ? nodes > 1 ? "Connect to the servers" : "Connect to the server"
			: nodes > 1 ? $"Create {nodes} servers and a load balancer on {newServer}" : $"Create a server on {newServer}", [CreatingServer, UsingServer]),
		new(nodes > 1 ? "Secure the servers and form the Kubernetes cluster" : $"Secure the server and install {runtime ?? "the runtime"}", [Preparing]),
		new("Upload the code", [UploadingSource]),
		new("Upload settings and secrets", [UploadingConfiguration]),
		new("Build, migrate and roll out", [Building]),
		new("Check it's live over HTTPS", [Verifying]),
	];

	public static IReadOnlyList<DeploymentStep> Rollback { get; } =
	[
		new("Connect to the server", [RollingBack]),
		new("Find the earlier build", [CheckingImage]),
		new("Upload its settings", [UploadingConfiguration]),
		new("Roll it out", [Releasing]),
		new("Check it's live over HTTPS", [Verifying]),
	];

	public static IReadOnlyList<DeploymentStep> Teardown { get; } =
	[
		new("Connect to the server", [Connecting]),
		new("Remove the app, its database and volumes (backups stay)", [Removing]),
	];
}
