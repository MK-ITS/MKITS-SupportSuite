// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Agent.Core.Tests;

/// <summary>
/// The test classes that open customer questions or inject input. <c>CustomerQuestions</c> is process-wide, so they run
/// one after another: a file question opened by one test would otherwise block the input of another.
/// </summary>
[CollectionDefinition(Name)]
public sealed class CustomerQuestionsGroup
{
    public const string Name = "Customer questions";
}
