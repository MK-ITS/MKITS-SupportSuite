// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Core.Sessions;

namespace MKITS.SupportSuite.Agent.Windows.UI;

/// <summary>Asks the end user whether a supporter may connect. Closing the window means "deny".</summary>
internal sealed class ConsentForm(ConsentPrompt prompt) : QuestionForm(
    UiText.Get("Consent_Title"),
    UiText.Format("Consent_Text", prompt.SupporterDisplayName, prompt.ServerHost),
    UiText.Get("Consent_Allow"),
    UiText.Get("Consent_Deny"),
    prompt.Recording ? UiText.Get("Recording_Consent") : null); // announced before the user agrees (ADR-0018, ADR-0031)
