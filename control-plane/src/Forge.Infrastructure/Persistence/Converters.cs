using System.Text.Json;
using Forge.Domain.Artifacts;
using Forge.Domain.Jobs;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Forge.Infrastructure.Persistence;

internal sealed class JobIdConverter() : ValueConverter<JobId, Guid>(id => id.Value, value => new JobId(value));

internal sealed class ArtifactIdConverter() : ValueConverter<ArtifactId, Guid>(id => id.Value, value => new ArtifactId(value));

internal sealed class LeaseIdConverter() : ValueConverter<LeaseId, Guid>(id => id.Value, value => new LeaseId(value));

internal sealed class JobTypeConverter() : ValueConverter<JobType, string>(type => type.Value, value => JobType.Parse(value));

/// <summary>Job labels stored as a JSON object of strings (jsonb).</summary>
internal sealed class LabelsConverter() : ValueConverter<IReadOnlyDictionary<string, string>, string>(
    labels => JsonSerializer.Serialize(labels, (JsonSerializerOptions?)null),
    json => JsonSerializer.Deserialize<Dictionary<string, string>>(json, (JsonSerializerOptions?)null)!);

/// <summary>Compares job labels by content: the domain never mutates them, but EF needs a snapshot of the value.</summary>
internal sealed class LabelsComparer() : ValueComparer<IReadOnlyDictionary<string, string>>(
    (left, right) => left == null ? right == null : right != null && left.Count == right.Count && !left.Except(right).Any(),
    labels => labels.OrderBy(label => label.Key, StringComparer.Ordinal).Aggregate(0, (hash, label) => HashCode.Combine(hash, label.Key, label.Value)),
    labels => new Dictionary<string, string>(labels, StringComparer.Ordinal));
