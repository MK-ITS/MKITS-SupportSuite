// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Server.Features.Audit;

/// <summary>
/// Well-known audit event types. Stable identifiers – they are stored and may be used by external tooling.
/// </summary>
public static class AuditEventTypes
{
    /// <summary>The parts before the dot, for the filter of the audit page.</summary>
    public static readonly IReadOnlyList<string> Areas =
        ["auth", "user", "ipban", "iplist", "session", "recording", "group", "enrollment_token", "device", "audit", "server"];

    public const string ServerStarted = "server.started";

    public const string AuditExported = "audit.exported";

    public const string IpBanCreated = "ipban.created";
    public const string IpBanLifted = "ipban.lifted";
    public const string IpListChanged = "iplist.changed";

    public const string LoginSucceeded = "auth.login_succeeded";
    public const string LoginFailed = "auth.login_failed";

    /// <summary>An Admin confirmed (or failed to confirm) a sensitive action with a two-factor code (security concept T4).</summary>
    public const string StepUpConfirmed = "auth.step_up_confirmed";

    public const string StepUpFailed = "auth.step_up_failed";
    public const string Logout = "auth.logout";

    public const string UserCreated = "user.created";
    public const string UserChanged = "user.changed";
    public const string UserDisabled = "user.disabled";
    public const string UserDeleted = "user.deleted";

    /// <summary>An Admin account was recovered from the server's command line (ADR-0038).</summary>
    public const string UserRecovered = "user.recovered";

    public const string SessionCreated = "session.created";
    public const string SessionAgentConnected = "session.agent_connected";
    public const string SessionViewerJoined = "session.viewer_joined";
    public const string SessionViewerLeft = "session.viewer_left";
    public const string SessionControlTaken = "session.control_taken";
    public const string SessionConsent = "session.consent";
    public const string SessionStarted = "session.started";
    public const string SessionSuspended = "session.suspended";
    public const string SessionResumed = "session.resumed";
    public const string SessionEnded = "session.ended";

    public const string GroupCreated = "group.created";
    public const string GroupChanged = "group.changed";
    public const string GroupDeleted = "group.deleted";
    public const string GroupPermissionChanged = "group.permission_changed";
    public const string EnrollmentTokenCreated = "enrollment_token.created";
    public const string EnrollmentTokenRevoked = "enrollment_token.revoked";

    public const string DeviceEnrolled = "device.enrolled";
    public const string DeviceApproved = "device.approved";
    public const string DeviceChanged = "device.changed";
    public const string DeviceDisabled = "device.disabled";
    public const string DeviceEnabled = "device.enabled";
    public const string DeviceRemoved = "device.removed";

    public const string RecordingStarted = "recording.started";
    public const string RecordingTruncated = "recording.truncated";
    public const string RecordingDeleted = "recording.deleted";
    public const string RecordingViewed = "recording.viewed";

    /// <summary>Entries older than the retention period were deleted; names the hash the remaining chain starts from.</summary>
    public const string AuditPurged = "audit.purged";

    /// <summary>The daily check found the chain damaged; also the durable start of the evidence hold (ADR-0035).</summary>
    public const string AuditIntegrityFailed = "audit.integrity_failed";

    /// <summary>The server's date jumped ahead; also the durable start of the pause in deleting (<see cref="RetentionGuard"/>).</summary>
    public const string ClockJumped = "server.clock_jumped";

    /// <summary>A newer server release was found and reported to the Admins (once per release).</summary>
    public const string ServerUpdateAvailable = "server.update_available";
}
