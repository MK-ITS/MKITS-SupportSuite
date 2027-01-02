// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Server.Features.Identity;

/// <summary>
/// Signals that someone's access may have shrunk: a user was disabled, deleted or lost the Admin role, a group permission
/// was changed, or logins ended (logout, password or second factor changed). The session hub then checks the supporters
/// connected to live sessions again – a viewer's permissions are otherwise fixed when it joins.
/// </summary>
public sealed class AccessChanges
{
    public event EventHandler? Changed;

    public void Notify() => Changed?.Invoke(this, EventArgs.Empty);
}
