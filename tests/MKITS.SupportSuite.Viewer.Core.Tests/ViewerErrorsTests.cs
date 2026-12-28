// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Viewer.Core.Sessions;

namespace MKITS.SupportSuite.Viewer.Core.Tests;

public sealed class ViewerErrorsTests
{
    [Theory]
    [InlineData(ViewerErrors.ConnectionLost, true)]
    [InlineData(ViewerErrors.ConnectionFailed, true)]
    [InlineData(ErrorCodes.AuthFailed, true)] // the one-time link expired while the browser asked or the app started
    [InlineData(ErrorCodes.AccessRevoked, false)] // a fresh link would be refused the same way
    [InlineData(ErrorCodes.ConsentDenied, false)]
    [InlineData(ViewerErrors.DeviceSignatureInvalid, false)]
    [InlineData(null, false)]
    public void OffersReopen_OnlyWhenAFreshLinkCanHelp(string? errorCode, bool expected) =>
        Assert.Equal(expected, ViewerErrors.OffersReopen(errorCode));
}
