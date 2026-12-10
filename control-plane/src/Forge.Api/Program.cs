using Forge.Api.Workers;
using Forge.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("Forge");
if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("The connection string 'Forge' is missing: set ConnectionStrings__Forge.");
}

builder.Services.AddForgePersistence(connectionString);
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

app.MapHealthChecks("/health");
app.MapGrpcService<WorkerGrpcService>();

await app.RunAsync();
