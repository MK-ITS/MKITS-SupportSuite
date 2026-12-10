// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Agent.Core.Sessions;

/// <summary>
/// Questions to the customer that are open right now – consent for a further supporter, an incoming file. While one is
/// open, supporters' input is not injected, so a supporter with control cannot answer the question in the customer's
/// place (docs/security-review.md, F9). Process-wide on purpose: the question and the input injection run in the same
/// process (the ad-hoc client; for installed agents the service, which asks for consent and injects input).
/// </summary>
public static class CustomerQuestions
{
    private static int _open;

    /// <summary>Whether a question waits for the customer's answer.</summary>
    public static bool IsOpen => Volatile.Read(ref _open) > 0;

    /// <summary>Marks a question as open until the returned scope is disposed.</summary>
    public static IDisposable Open()
    {
        Interlocked.Increment(ref _open);
        return new Scope();
    }

    private sealed class Scope : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref _open);
            }
        }
    }
}
