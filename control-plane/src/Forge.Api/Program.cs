using System.Text.Json.Serialization;
using Forge.Api;
using Forge.Api.Artifacts;
using Forge.Api.BackgroundTasks;
using Forge.Api.Jobs;
using Forge.Api.JobTypes;
using Forge.Api.OpenApi;
using Forge.Api.Workers;
using Forge.Application;
using Forge.Application.Artifacts;
using Forge.Application.Jobs;
using Forge.Application.JobTypes;
using Forge.Application.Workers;
using Forge.Infrastructure;
using Forge.Infrastructure.Artifacts;
using Forge.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

// "Forge.Api migrate": applies the database migrations, then exits (deployments other than development).
var migrateOnly = args is ["migrate"];

var connectionString = builder.Configuration.GetConnectionString("Forge");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("The connection string 'Forge' is missing: set ConnectionStrings__Forge.");
}

// The migrations need no artifact directory.
var artifactsRoot = builder.Configuration["Artifacts:RootPath"];
if (string.IsNullOrWhiteSpace(artifactsRoot) && !migrateOnly)
{
    throw new InvalidOperationException("The artifact directory is missing: set Artifacts__RootPath.");
}

var artifactLimits = new ArtifactLimits
{
    MaxSizeBytes = builder.Configuration.GetValue("Artifacts:MaxSizeBytes", ArtifactLimits.DefaultMaxSizeBytes),
};
if (artifactLimits.MaxSizeBytes <= 0)
{
    throw new InvalidOperationException("Artifacts:MaxSizeBytes must be positive.");
}

var (workerSettings, leaseReaperSettings, retrySettings) = TimingSettings.Read(builder.Configuration);

// The migrations need no job type catalogue.
if (!migrateOnly)
{
    var jobTypes = builder.Configuration.GetSection(JobTypeCatalog.Section).Get<Dictionary<string, JobTypeSettings?>>();
    builder.Services.AddSingleton(JobTypeCatalog.Create(jobTypes));
}

builder.Services.AddForgePersistence(connectionString);
if (!string.IsNullOrWhiteSpace(artifactsRoot))
{
    // A relative artifact directory is relative to the content root.
    builder.Services.AddForgeFileSystemArtifactStore(Path.Combine(builder.Environment.ContentRootPath, artifactsRoot));
}

builder.Services.AddSingleton(artifactLimits);
builder.Services.AddSingleton(workerSettings);
builder.Services.AddSingleton(leaseReaperSettings);
builder.Services.AddSingleton(retrySettings.ToPolicy());
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddSingleton<IRandom, SystemRandom>();
builder.Services.AddScoped<SubmitJob>();
builder.Services.AddScoped<RetryJob>();
builder.Services.AddScoped<CancelJob>();
builder.Services.AddScoped<GetJob>();
builder.Services.AddScoped<ListJobs>();
builder.Services.AddScoped<UploadArtifact>();
builder.Services.AddScoped<DownloadArtifact>();
builder.Services.AddScoped<RegisterWorker>();
builder.Services.AddScoped<DeregisterWorker>();
builder.Services.AddScoped<DrainWorker>();
builder.Services.AddScoped<ListWorkers>();
builder.Services.AddScoped<ListJobTypes>();
builder.Services.AddScoped<LeaseJobs>();
builder.Services.AddScoped<Heartbeat>();
builder.Services.AddScoped<CompleteJob>();
builder.Services.AddScoped<FailJob>();
builder.Services.AddScoped<ReapExpiredLeases>();
builder.Services.AddScoped<MarkSilentWorkersOffline>();

// Recovery after a worker failure (F016); not started by "migrate".
builder.Services.AddHostedService<LeaseReaper>();
builder.Services.AddHostedService<WorkerLivenessTracker>();

builder.Services.AddProblemDetails();
builder.Services.ConfigureHttpJsonOptions(options =>
{
    // Numbers must be JSON numbers ("3" is refused), enums are written by name.
    options.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.AddForgeOpenApi();
builder.Services.AddGrpc();
builder.Services.AddHealthChecks();

var app = builder.Build();

if (migrateOnly)
{
    await app.Services.MigrateForgeDatabaseAsync();
    return;
}

if (app.Environment.IsDevelopment())
{
    await app.Services.MigrateForgeDatabaseAsync();
}

// Errors as application/problem+json (RFC 9457): unhandled exceptions, and statuses without a body.
app.UseExceptionHandler();
app.UseStatusCodePages();

app.MapHealthChecks("/health");
app.MapOpenApi();
app.MapJobEndpoints();
app.MapArtifactEndpoints();
app.MapWorkerEndpoints();
app.MapJobTypeEndpoints();
app.MapGrpcService<WorkerGrpcService>();

await app.RunAsync();
