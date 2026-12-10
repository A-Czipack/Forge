using System.Text.Json.Serialization;
using Forge.Api.Jobs;
using Forge.Api.OpenApi;
using Forge.Api.Workers;
using Forge.Application;
using Forge.Application.Jobs;
using Forge.Infrastructure;
using Forge.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Forge");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("The connection string 'Forge' is missing: set ConnectionStrings__Forge.");
}

builder.Services.AddForgePersistence(connectionString);
builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddScoped<SubmitJob>();
builder.Services.AddScoped<GetJob>();
builder.Services.AddScoped<ListJobs>();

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

// "Forge.Api migrate": applies the database migrations, then exits (deployments other than development).
if (args is ["migrate"])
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
app.MapGrpcService<WorkerGrpcService>();

await app.RunAsync();
