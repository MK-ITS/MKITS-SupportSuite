// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace MKITS.SupportSuite.Server.Infrastructure.Data;

/// <summary>Tells failures of the database from cancellations and disposed services.</summary>
public static class DatabaseErrors
{
    /// <summary>The database is busy, full or not reachable (Entity Framework reports some of that as an invalid operation).</summary>
    public static bool IsDatabaseProblem(Exception exception) =>
        exception is DbUpdateException or DbException || (exception is InvalidOperationException and not ObjectDisposedException);
}
