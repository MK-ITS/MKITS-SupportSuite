// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;
using MKITS.SupportSuite.Common.Viewer;
using MKITS.SupportSuite.Server.Features.Devices;
using MKITS.SupportSuite.Server.Features.Identity;
using MKITS.SupportSuite.Server.Features.Sessions;
using MKITS.SupportSuite.Server.Infrastructure.Configuration;

namespace MKITS.SupportSuite.Server.Features.Relay;

/// <summary>
/// The browser viewer page <c>/sessions/{id}/view</c> (Phase 9). Plain server-rendered HTML (no Blazor): the
/// TypeScript viewer (src/Viewer/web → wwwroot/viewer/viewer.js) needs a fresh one-time ticket, the session id and
/// the localized texts, which are rendered as data attributes and a JSON data block (no inline script, strict CSP).
/// </summary>
public static class ViewerPage
{
    public const string Path = "/sessions/{sessionId:guid}/view";

    /// <summary>"Open in the desktop viewer" (ADR-0032): redirects to a <c>mkits-viewer://</c> link with a fresh ticket.</summary>
    public const string AppLinkPath = "/sessions/{sessionId:guid}/app";

    /// <summary>
    /// A fresh one-time ticket as JSON, for the open viewer page to reconnect after a lost connection without a reload.
    /// Same checks as the page; readable only by same-origin scripts (no CORS), so another site cannot obtain one.
    /// </summary>
    public const string TicketPath = "/sessions/{sessionId:guid}/ticket";

    /// <summary>Longest session label in the tab title.</summary>
    private const int MaxLabelLength = 60;

    /// <summary>
    /// The default policy plus <c>style-src 'unsafe-inline'</c>: the terminal (xterm.js) creates &lt;style&gt; elements
    /// at runtime. Scripts stay strictly same-origin, so this does not allow script injection.
    /// </summary>
    internal const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; " +
        "frame-ancestors 'none'; base-uri 'self'; form-action 'self'; object-src 'none'";

    /// <summary>Texts used by the viewer; keys are looked up in SharedResource (EN/DE).</summary>
    internal static readonly string[] TextKeys =
    [
        "Viewer_Connecting", "Viewer_Closed", "Viewer_Reconnecting", "Viewer_SecurityCode", "Viewer_Monitor", "Viewer_Primary", "Viewer_ChatYou", "Viewer_ChatSupporter", "Viewer_ChatNotShown",
        "Viewer_ClipboardDenied", "Viewer_ClipboardCopied", "Viewer_ClipboardReceived", "Viewer_TypeTooLong", "Viewer_ClipboardTooLarge", "Viewer_ClipboardEmpty", "Viewer_NotConnected", "Viewer_NoScreen", "Viewer_InputBlocked",
        "Viewer_Watching", "Viewer_ViewOnly", "Viewer_Others", "Viewer_OwnOtherWindow", "Viewer_ControlTaken",
        "Viewer_FileOffered", "Viewer_FileAccept", "Viewer_FileDecline", "Viewer_FileDownload", "Viewer_FileFailed", "Viewer_EndConfirm", "Viewer_EndConfirmAll", "Viewer_FileTooMany", "Viewer_EndsSoon", "Viewer_FolderNotSent",
        "Viewer_FileFailedBecause", "Viewer_FileReason_io", "Viewer_FileReason_disk_full", "Viewer_FileReason_checksum", "Viewer_FileReason_invalid_chunk",
        "Viewer_FileReason_timeout", "Viewer_FileReason_connection", "Viewer_FileReason_cancelled", "Viewer_FileReason_busy", "Viewer_FileReason_no_user",
        "Viewer_FileOffering", "Viewer_FileSent", "Viewer_FileNotSent", "Viewer_FileTooLarge", "Viewer_FileBusy",
        "Viewer_Terminal", "Viewer_TerminalClose", "Viewer_TerminalExited", "Viewer_TerminalLost", "Viewer_TerminalRefused",
        "Viewer_TerminalElevated", "Viewer_TerminalElevatedRefused",
        "Viewer_Status_WAITING_FOR_AGENT", "Viewer_Status_WAITING_FOR_VIEWER", "Viewer_Status_AWAITING_CONSENT",
        "Viewer_Status_ACTIVE", "Viewer_Status_SUSPENDED", "Viewer_Status_ENDED",
        "Viewer_Error_CONSENT_DENIED", "Viewer_Error_SESSION_ENDED", "Viewer_Error_AUTH_FAILED", "Viewer_Error_RATE_LIMITED",
        "Viewer_Error_KEY_EXCHANGE_FAILED", "Viewer_Error_DEVICE_SIGNATURE_INVALID", "Viewer_Error_NOT_AUTHORIZED",
        "Viewer_Error_ACCESS_REVOKED", "Viewer_Error_PROTOCOL_MISMATCH", "Viewer_Error_MESSAGE_TOO_LARGE", "Viewer_Error_INTERNAL",
        "Viewer_Error_IP_BLOCKED", "Viewer_Error_Generic",
        "Sessions_EndReason_code_expired", "Sessions_EndReason_revoked", "Sessions_EndReason_ended_by_supporter",
        "Sessions_EndReason_ended_by_customer", "Sessions_EndReason_consent_denied", "Sessions_EndReason_consent_timeout",
        "Sessions_EndReason_no_viewer", "Sessions_EndReason_connection_lost", "Sessions_EndReason_max_duration",
        "Sessions_EndReason_server_restart", "Sessions_EndReason_device_disabled", "Sessions_EndReason_client_outdated",
    ];

    public static IEndpointRouteBuilder MapViewerPage(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGet(Path, RenderAsync).RequireAuthorization(Policies.Supporter);
        endpoints.MapGet(AppLinkPath, OpenInAppAsync).RequireAuthorization(Policies.Supporter);
        endpoints.MapGet(TicketPath, IssueTicketAsync).RequireAuthorization(Policies.Supporter);
        return endpoints;
    }

    private static async Task<IResult> RenderAsync(
        Guid sessionId,
        HttpContext context,
        SessionService sessions,
        DeviceService devices,
        IAuthorizationService authorization,
        IStringLocalizer<SharedResource> localizer,
        IOptionsMonitor<Features.Sessions.SessionOptions> sessionOptions,
        TimeProvider clock)
    {
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return Results.Forbid();
        }

        var isAdmin = (await authorization.AuthorizeAsync(context.User, Policies.Admin).ConfigureAwait(false)).Succeeded;
        var ticket = await sessions.IssueViewerTicketAsync(sessionId, userId, isAdmin, context.RequestAborted).ConfigureAwait(false);
        if (ticket is null)
        {
            return Results.Redirect("/sessions");
        }

        var displayName = await sessions.GetActiveUserDisplayNameAsync(userId, context.RequestAborted).ConfigureAwait(false) ?? string.Empty;
        var facts = await sessions.GetFactsAsync(sessionId, context.RequestAborted).ConfigureAwait(false);
        var deviceKey = facts?.DeviceId is { } deviceId
            ? await devices.GetPublicKeyAsync(deviceId, context.RequestAborted).ConfigureAwait(false)
            : null;

        // The page carries a one-time ticket: never cache it.
        context.Response.Headers.CacheControl = "no-store";
        context.Items[Infrastructure.Security.SecurityHeadersMiddleware.PolicyOverrideKey] = ContentSecurityPolicy;
        var endsIn = facts?.CreatedAt is { } created ? EndsIn(created, sessionOptions.CurrentValue.MaxDuration, clock.GetUtcNow()) : (TimeSpan?)null;
        return Results.Content(Render(sessionId, ticket, displayName, localizer, deviceKey, SessionLabel(facts), endsIn), "text/html; charset=utf-8");
    }

    private static async Task<IResult> IssueTicketAsync(
        Guid sessionId,
        HttpContext context,
        SessionService sessions,
        IAuthorizationService authorization)
    {
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return Results.Forbid();
        }

        var isAdmin = (await authorization.AuthorizeAsync(context.User, Policies.Admin).ConfigureAwait(false)).Succeeded;
        var ticket = await sessions.IssueViewerTicketAsync(sessionId, userId, isAdmin, context.RequestAborted).ConfigureAwait(false);

        // The answer carries a one-time ticket: never cache it. Not found: the session ended or is not this supporter's.
        context.Response.Headers.CacheControl = "no-store";
        return ticket is null ? Results.NotFound() : Results.Json(new TicketResponse(ticket));
    }

    /// <summary>
    /// Hands the session to the native viewer (ADR-0032): the browser follows the redirect to the <c>mkits-viewer://</c>
    /// link and starts the app registered for the user. The link carries the same as the page – a fresh one-time ticket,
    /// the supporter's display name (chat author) and, for permanent devices, the enrolled device key. Without a server URL the app can use (https, or http on
    /// loopback), the browser viewer opens instead.
    /// </summary>
    private static async Task<IResult> OpenInAppAsync(
        Guid sessionId,
        HttpContext context,
        SessionService sessions,
        DeviceService devices,
        IAuthorizationService authorization,
        IOptions<MkitsOptions> options,
        IOptionsMonitor<Features.Sessions.SessionOptions> sessionOptions,
        TimeProvider clock)
    {
        if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return Results.Forbid();
        }

        var server = new Uri(options.Value.PublicBaseUrl);
        if (!ViewerLaunchLink.IsSupportedServer(server))
        {
            return Results.Redirect($"/sessions/{sessionId}/view");
        }

        var isAdmin = (await authorization.AuthorizeAsync(context.User, Policies.Admin).ConfigureAwait(false)).Succeeded;
        var ticket = await sessions.IssueViewerTicketAsync(sessionId, userId, isAdmin, context.RequestAborted).ConfigureAwait(false);
        if (ticket is null)
        {
            return Results.Redirect("/sessions");
        }

        var facts = await sessions.GetFactsAsync(sessionId, context.RequestAborted).ConfigureAwait(false);
        var deviceKey = facts?.DeviceId is { } deviceId
            ? await devices.GetPublicKeyAsync(deviceId, context.RequestAborted).ConfigureAwait(false)
            : null;
        var displayName = await sessions.GetActiveUserDisplayNameAsync(userId, context.RequestAborted).ConfigureAwait(false);
        var endsIn = facts?.CreatedAt is { } created ? EndsIn(created, sessionOptions.CurrentValue.MaxDuration, clock.GetUtcNow()) : (TimeSpan?)null;
        var link = ViewerLaunchLink.Create(server, sessionId, ticket, deviceKey, displayName, endsIn, SessionLabel(facts));

        // The redirect carries a one-time ticket: never cache it.
        context.Response.Headers.CacheControl = "no-store";
        return Results.Redirect(link.ToString());
    }

    /// <summary>
    /// What tells this session's tab apart from the others: the customer label the supporter typed, else the computer's
    /// name. Clipped; the computer's name comes from the customer's side and is encoded like everything else.
    /// </summary>
    internal static string? SessionLabel(SessionFacts? facts)
    {
        var label = (string.IsNullOrWhiteSpace(facts?.CustomerLabel) ? facts?.AgentMachineName : facts!.CustomerLabel)?.Trim();
        if (string.IsNullOrEmpty(label))
        {
            return null;
        }

        if (label.Length <= MaxLabelLength)
        {
            return label;
        }

        // One place for the ellipsis, so browser and desktop title (launch link: 60 at most) are the same.
        var cut = MaxLabelLength - 1;
        if (char.IsHighSurrogate(label[cut - 1]))
        {
            cut--; // never split a character
        }

        return label[..cut] + "…";
    }

    /// <summary>
    /// How long the session has left until the server ends it for its maximum duration (<c>Mkits:Sessions:MaxDuration</c>,
    /// counted from its creation). Relative, so the supporter's clock does not matter; the viewer warns before the end.
    /// </summary>
    internal static TimeSpan EndsIn(DateTimeOffset createdAt, TimeSpan maxDuration, DateTimeOffset now)
    {
        var left = createdAt + maxDuration - now;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    internal static string Render(
        Guid sessionId, string ticket, string displayName, IStringLocalizer localizer, byte[]? deviceKey = null, string? sessionLabel = null, TimeSpan? endsIn = null)
    {
        var html = HtmlEncoder.Default;
        string T(string key) => html.Encode(localizer[key].Value);

        // Several sessions in several tabs: the label comes first, so it stays visible in a narrow tab.
        var title = sessionLabel is null ? T("Viewer_Title") : html.Encode(sessionLabel) + " – " + T("Viewer_Title");

        // System.Text.Json escapes <, >, & and quotes by default, so the block cannot break out of its <script> element.
        var texts = JsonSerializer.Serialize(TextKeys.ToDictionary(k => k, k => localizer[k].Value));

        // Base64 contains only [A-Za-z0-9+/=] – safe inside a quoted attribute.
        var deviceKeyAttribute = deviceKey is null ? string.Empty : $" data-device-key=\"{Convert.ToBase64String(deviceKey)}\"";

        // Digits only – safe inside a quoted attribute.
        var endsInAttribute = endsIn is { } left
            ? string.Create(CultureInfo.InvariantCulture, $" data-ends-in-ms=\"{(long)left.TotalMilliseconds}\"")
            : string.Empty;

        var page = new StringBuilder();
        page.Append(CultureInfo.InvariantCulture, $"""
            <!DOCTYPE html>
            <html lang="{html.Encode(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName)}">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="referrer" content="no-referrer">
            <title>{title}</title>
            <link rel="stylesheet" href="/css/app.css">
            <link rel="stylesheet" href="/viewer/viewer.css">
            </head>
            <body class="viewer-page">
            <div id="viewer" data-session-id="{html.Encode(sessionId.ToString())}" data-ticket="{html.Encode(ticket)}" data-ws="/ws/viewer" data-supporter="{html.Encode(displayName)}"{deviceKeyAttribute}{endsInAttribute}>
              <header class="viewer-toolbar">
                <a href="/sessions">{T("Viewer_Back")}</a>
                <span id="viewer-status" role="status" aria-live="polite"></span>
                <span id="viewer-others" hidden></span>
                <button type="button" id="viewer-control" title="{T("Viewer_TakeControlHint")}" hidden>{T("Viewer_TakeControl")}</button>
                <span id="viewer-code" class="security-code" title="{T("Viewer_SecurityCodeHint")}" hidden></span>
                <select id="viewer-monitor" aria-label="{T("Viewer_Monitor")}" hidden></select>
                <select id="viewer-quality" aria-label="{T("Viewer_Quality")}" title="{T("Viewer_Quality")}">
                  <option value="speed">{T("Viewer_Quality_Speed")}</option>
                  <option value="balanced" selected>{T("Viewer_Quality_Balanced")}</option>
                  <option value="best">{T("Viewer_Quality_Best")}</option>
                </select>
                <button type="button" class="secondary" id="viewer-actual-size" aria-pressed="false" title="{T("Viewer_ActualSizeHint")}">{T("Viewer_ActualSize")}</button>
                <button type="button" class="secondary" id="viewer-fullscreen" aria-pressed="false" title="{T("Viewer_FullscreenHint")}">{T("Viewer_Fullscreen")}</button>
                <button type="button" class="secondary" data-special="CTRL_ALT_DEL" data-needs="control">{T("Viewer_Key_CtrlAltDel")}</button>
                <button type="button" class="secondary" data-special="WIN" data-needs="control">{T("Viewer_Key_Win")}</button>
                <button type="button" class="secondary" data-special="ALT_TAB" data-needs="control">{T("Viewer_Key_AltTab")}</button>
                <button type="button" class="secondary" data-special="PRINT_SCREEN" data-needs="control">{T("Viewer_Key_PrintScreen")}</button>
                <button type="button" class="secondary" id="viewer-clipboard-send" data-needs="clipboard">{T("Viewer_ClipboardSend")}</button>
                <button type="button" class="secondary" id="viewer-clipboard-type" data-needs="control" title="{T("Viewer_ClipboardTypeHint")}">{T("Viewer_ClipboardType")}</button>
                <button type="button" class="secondary" id="viewer-clipboard-copy" hidden>{T("Viewer_ClipboardCopy")}</button>
                <button type="button" class="secondary" id="viewer-file-send" data-needs="files">{T("Viewer_FileSend")}</button>
                <button type="button" class="secondary" id="viewer-terminal-open" data-needs="shell">{T("Viewer_Terminal")}</button>
                <button type="button" class="secondary" id="viewer-terminal-elevated" data-needs="shell shell_admin" title="{T("Viewer_TerminalElevatedHint")}">{T("Viewer_TerminalElevated")}</button>
                <input type="file" id="viewer-file-input" hidden>
                <button type="button" class="danger" id="viewer-end">{T("Sessions_Action_End")}</button>
              </header>
              <main class="viewer-main">
                <div class="viewer-stage" id="viewer-stage">
                  <canvas id="viewer-canvas" aria-label="{T("Viewer_ScreenLabel")}"></canvas>
                  <section id="viewer-terminals" class="viewer-terminals" aria-label="{T("Viewer_Terminal")}" hidden></section>
                </div>
                <aside class="viewer-chat" aria-label="{T("Viewer_Chat")}">
                  <ol id="viewer-chat-log" aria-live="polite"></ol>
                  <form id="viewer-chat-form" autocomplete="off">
                    <input id="viewer-chat-input" maxlength="4000" aria-label="{T("Viewer_Chat")}">
                    <button type="submit">{T("Viewer_ChatSend")}</button>
                  </form>
                </aside>
              </main>
            </div>
            <script type="application/json" id="viewer-texts">{texts}</script>
            <script type="module" src="/viewer/viewer.js"></script>
            </body>
            </html>
            """);
        return page.ToString();
    }

    private sealed record TicketResponse(string Ticket);
}
