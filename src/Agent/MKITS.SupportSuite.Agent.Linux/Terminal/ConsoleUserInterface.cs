// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Sessions;

namespace MKITS.SupportSuite.Agent.Linux.Terminal;

/// <summary>
/// Terminal user interface of the Linux ad-hoc client (Phase 11A; a graphical window follows): status lines, the
/// consent question on the terminal, chat messages and the security code. The session can always be ended with Ctrl+C.
/// </summary>
internal sealed class ConsoleUserInterface : IAgentUserInterface, IChatPresenter, IDisposable
{
    private readonly ConsoleLineReader _input;
    private readonly SemaphoreSlim _question = new(1, 1);

    /// <param name="input">The terminal's lines, shared with the client's other questions (a new code).</param>
    public ConsoleUserInterface(ConsoleLineReader input) => _input = input;

    public async Task<bool> RequestConsentAsync(ConsentPrompt prompt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        // One question at a time; a withdrawn one gives up its turn at once.
        await _question.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Write(Ui.Format("Consent_Question", prompt.SupporterDisplayName, prompt.OperatorName, prompt.ServerHost));
            Write(Ui.Format("Consent_Permissions", string.Join(", ", prompt.Permissions.Select(p => Ui.Get("Permission_" + p)))));
            if (prompt.Recording)
            {
                Write(Ui.Get("Recording_Consent"));
            }

            Console.Write(Ui.Get("Consent_Prompt") + " ");
            string? answer;
            try
            {
                answer = (await _input.ReadLineAsync(cancellationToken).ConfigureAwait(false))?.Trim();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The request timed out or the supporter left: an answer typed now would go nowhere.
                Console.WriteLine();
                Write(Ui.Format("Consent_Withdrawn", prompt.SupporterDisplayName));
                throw;
            }

            return string.Equals(answer, Ui.Get("Consent_YesLetter"), StringComparison.OrdinalIgnoreCase)
                || string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            _question.Release();
        }
    }

    public void OnRecordingChanged(bool recording)
    {
        if (recording)
        {
            Write(Ui.Get("Recording_Banner"));
        }
    }

    public void OnStatusChanged(AgentStatus status, string? detail) => Write(status switch
    {
        AgentStatus.Connecting => Ui.Format("Status_Connecting", detail),
        AgentStatus.WaitingForSupporter => Ui.Format("Status_WaitingForSupporter", detail),
        AgentStatus.AwaitingConsent => Ui.Get("Status_AwaitingConsent"),
        AgentStatus.Active => Ui.Get("Status_Active"),
        AgentStatus.Reconnecting => Ui.Get("Status_Reconnecting"),
        _ => detail is not null && string.Equals(detail, detail.ToUpperInvariant(), StringComparison.Ordinal)
            ? Ui.ForError(detail)
            : Ui.Get("Status_Ended"),
    });

    public void OnSupportersChanged(IReadOnlyList<string> displayNames)
    {
        ArgumentNullException.ThrowIfNull(displayNames);
        if (displayNames.Count > 0)
        {
            Write(Ui.Format("Supporters", string.Join(", ", displayNames)));
        }
    }

    public void OnSecurityCode(string supporterDisplayName, string securityCode) =>
        Write(Ui.Format("SecurityCode", supporterDisplayName, securityCode));

    public void ShowMessage(string author, string text, DateTimeOffset timestamp) =>
        Write($"[{timestamp.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)}] {author}: {text}");

    public void Dispose() => _question.Dispose();

    private static void Write(string line) => Console.WriteLine(line);
}
