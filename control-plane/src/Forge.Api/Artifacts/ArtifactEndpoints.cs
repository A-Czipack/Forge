using System.ComponentModel;
using Forge.Application.Artifacts;
using Forge.Domain.Artifacts;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Forge.Api.Artifacts;

/// <summary>Public REST API of the artifacts (ADR-0009), under <c>/api/v1/artifacts</c>: files exchanged by reference, streamed.</summary>
public static class ArtifactEndpoints
{
    public const string FileNameHeader = UploadArtifact.Fields.FileName;

    public const string JobIdHeader = UploadArtifact.Fields.JobId;

    public static IEndpointRouteBuilder MapArtifactEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var artifacts = endpoints.MapGroup("/api/v1/artifacts").WithTags("Artifacts");

        artifacts.MapPost("/", UploadAsync)
            .WithName("UploadArtifact")
            .WithSummary("Upload an artifact.")
            .WithDescription(
                "Stores the request body, streamed, as a new immutable artifact, and answers 201 with its Location once it is "
                + "completely stored. The body is the raw content, of any media type (Content-Type, application/octet-stream when absent). "
                + "Above the maximum size (1 GiB by default), 413 and nothing is stored; an interrupted upload leaves nothing either.")
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .AddOpenApiOperationTransformer(ArtifactsOpenApi.DescribeUpload);

        artifacts.MapGet("/{id:guid}", DownloadAsync)
            .WithName("DownloadArtifact")
            .WithSummary("Download an artifact.")
            .WithDescription(
                "Content of the artifact, streamed, with its media type, its Content-Length, its SHA-256 as ETag "
                + "(If-None-Match answers 304) and, when it was uploaded with a file name, a Content-Disposition attachment.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .AddOpenApiOperationTransformer(ArtifactsOpenApi.DescribeDownload);

        return endpoints;
    }

    public static string Location(Guid artifactId) => $"/api/v1/artifacts/{artifactId}";

    private static async Task<Results<Created<ArtifactResponse>, ValidationProblem, ProblemHttpResult>> UploadAsync(
        HttpRequest request,
        [FromHeader(Name = FileNameHeader)]
        [Description("File name of the content, given back by the download: 1 to 255 characters, without path separator. An empty value counts as absent.")]
        string? fileName,
        [FromHeader(Name = JobIdHeader)]
        [Description("Id of the job whose attempt produces the artifact, recorded with it; sent by the workers. 400 when no job has this id. An empty value counts as absent.")]
        string? jobId,
        [FromServices] UploadArtifact uploadArtifact,
        CancellationToken cancellationToken)
    {
        // The maximum size is enforced while the body is streamed (413 problem), not by the server limit (30 MB by default).
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
        {
            bodySize.MaxRequestBodySize = null;
        }

        var command = new UploadArtifactCommand(request.Body, request.ContentType, fileName, request.ContentLength, jobId);
        switch (await uploadArtifact.ExecuteAsync(command, cancellationToken))
        {
            case ArtifactUploaded uploaded:
                var response = ArtifactResponse.From(uploaded.Artifact);
                return TypedResults.Created(Location(response.Id), response);

            case ArtifactTooLarge tooLarge:
                return TypedResults.Problem(
                    statusCode: StatusCodes.Status413PayloadTooLarge,
                    detail: $"The artifact must not exceed {tooLarge.MaxSizeBytes} bytes.",
                    extensions: new Dictionary<string, object?> { ["maxSizeBytes"] = tooLarge.MaxSizeBytes });

            case UploadInvalid invalid:
                return TypedResults.ValidationProblem(invalid.Errors, title: "The artifact upload is invalid.");

            default:
                throw new InvalidOperationException("Unexpected upload result.");
        }
    }

    private static async Task<Results<FileStreamHttpResult, ProblemHttpResult>> DownloadAsync(
        [Description("Artifact id, as returned by the upload.")] Guid id,
        [FromServices] DownloadArtifact downloadArtifact,
        CancellationToken cancellationToken)
    {
        var found = id == Guid.Empty ? null : await downloadArtifact.ExecuteAsync(new ArtifactId(id), cancellationToken);
        if (found is null)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, detail: $"No artifact has the id {id}.");
        }

        var artifact = found.Artifact;
        return TypedResults.Stream(
            found.Content,
            artifact.ContentType,
            fileDownloadName: artifact.FileName,
            entityTag: new EntityTagHeaderValue($"\"{artifact.Sha256}\""));
    }
}
