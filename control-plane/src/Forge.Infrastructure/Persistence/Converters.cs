using Forge.Domain.Jobs;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Forge.Infrastructure.Persistence;

internal sealed class JobIdConverter() : ValueConverter<JobId, Guid>(id => id.Value, value => new JobId(value));

internal sealed class LeaseIdConverter() : ValueConverter<LeaseId, Guid>(id => id.Value, value => new LeaseId(value));

internal sealed class JobTypeConverter() : ValueConverter<JobType, string>(type => type.Value, value => JobType.Parse(value));
