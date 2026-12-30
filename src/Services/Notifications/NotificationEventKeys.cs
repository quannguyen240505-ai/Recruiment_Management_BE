using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Recruitment.Api.Services.Notifications;

public static class NotificationEventKeys
{
    public static string ApplicationSubmitted(string applicationId) =>
        Hash($"application:{RequiredId(applicationId)}:submitted");

    public static string ApplicationStatusChanged(string applicationId, long statusVersion) =>
        Hash($"application:{RequiredId(applicationId)}:status:{Version(statusVersion)}");

    public static string InterviewSchedule(string interviewId, long scheduleVersion) =>
        Hash($"interview:{RequiredId(interviewId)}:schedule:{Version(scheduleVersion)}");

    private static string Hash(string logicalKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(logicalKey)));

    internal static string RequiredId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 450)
            throw new ArgumentException("Invalid event entity identifier.");
        return id;
    }

    private static string Version(long value) => value > 0
        ? value.ToString(CultureInfo.InvariantCulture)
        : throw new ArgumentOutOfRangeException(nameof(value));
}
