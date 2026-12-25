// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Files;

namespace MKITS.SupportSuite.Common.Tests;

public sealed class TransferFilesTimeoutTests
{
    [Fact]
    public void QuestionTimeout_EndsBeforeTheSenderStopsWaiting()
    {
        // The gap must cover the network delay of the answer, with room to spare, but not shorten the question much.
        var gap = TransferFiles.DecisionTimeout - TransferFiles.QuestionTimeout;

        Assert.InRange(gap, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30));
    }
}
