using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.RegularExpressions;
using Recruitment.Api.Entities;

namespace Recruitment.Api.Dtos.Interviews;

public sealed record InterviewSchedule(DateTime ScheduledAtUtc, InterviewMode Mode, string? MeetingLink, string? Location);

public abstract class InterviewScheduleRequest : IValidatableObject
{
    private static readonly Regex Timestamp = new(
        @"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?(?:Z|[+-][0-9]{2}:[0-9]{2})$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    [Required]
    [StringLength(33)]
    public string? ScheduledAtUtc { get; init; }

    [Required]
    public string? Mode { get; init; }

    [StringLength(2048)]
    public string? MeetingLink { get; init; }

    [StringLength(500)]
    public string? Location { get; init; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!TryReadTimestamp(out _))
            yield return new ValidationResult("ScheduledAtUtc must be an ISO 8601 timestamp with Z or a UTC offset.", [nameof(ScheduledAtUtc)]);

        if (Mode is not ("ONLINE" or "OFFLINE"))
            yield return new ValidationResult("Mode must be ONLINE or OFFLINE.", [nameof(Mode)]);

        var link = Normalize(MeetingLink);
        if ((Mode == "ONLINE" && link is null) || (link is not null && !IsHttpUrl(link)))
            yield return new ValidationResult("Provide a valid absolute HTTP(S) meeting link for ONLINE interviews.", [nameof(MeetingLink)]);

        if (Mode == "OFFLINE" && Normalize(Location) is null)
            yield return new ValidationResult("Location is required for OFFLINE interviews.", [nameof(Location)]);
    }

    public InterviewSchedule ToSchedule()
    {
        Validator.ValidateObject(this, new ValidationContext(this), validateAllProperties: true);
        TryReadTimestamp(out var scheduledAt);
        return new InterviewSchedule(scheduledAt.UtcDateTime, Enum.Parse<InterviewMode>(Mode!),
            Normalize(MeetingLink), Normalize(Location));
    }

    private bool TryReadTimestamp(out DateTimeOffset value)
    {
        value = default;
        return ScheduledAtUtc is { Length: <= 33 } timestamp && Timestamp.IsMatch(timestamp)
            && DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    private static bool IsHttpUrl(string input) =>
        Uri.IsWellFormedUriString(input, UriKind.Absolute) &&
        Uri.TryCreate(input, UriKind.Absolute, out var uri) && uri.Host.Length > 0 &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed class CreateInterviewRequest : InterviewScheduleRequest
{
    [Required]
    [Range(typeof(long), "0", "9223372036854775807")]
    public long? ExpectedApplicationVersion { get; init; }
}

public sealed class RescheduleInterviewRequest : InterviewScheduleRequest
{
    [Required]
    [Range(typeof(long), "1", "9223372036854775807")]
    public long? ExpectedVersion { get; init; }
}

public sealed class RecordInterviewResultRequest
{
    [Required]
    [StringLength(2000)]
    public string? ResultNote { get; init; }

    [Required]
    [Range(typeof(long), "1", "9223372036854775807")]
    public long? ExpectedVersion { get; init; }
}
