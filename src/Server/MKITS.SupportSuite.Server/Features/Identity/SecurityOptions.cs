// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>Account security settings (<c>Mkits:Security</c>).</summary>
public sealed class SecurityOptions
{
    public const string SectionName = "Mkits:Security";

    /// <summary>
    /// Two-factor authentication also for Users (always required for Admins). A User without it is sent to the set-up
    /// page after login and can open no session, device list or viewer until it is set up.
    /// </summary>
    public bool RequireTwoFactorForUsers { get; set; }
}
