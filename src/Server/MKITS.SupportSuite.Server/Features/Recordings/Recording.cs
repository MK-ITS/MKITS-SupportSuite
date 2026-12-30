// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Server.Features.Recordings;

/// <summary>A session recording (data-model.md): the encrypted file under <c>/data/recordings</c> and its facts.</summary>
public sealed class Recording
{
    public Guid Id { get; set; }

    public Guid SessionId { get; set; }

    /// <summary>File name in the recordings folder (no path).</summary>
    public string FileName { get; set; } = string.Empty;

    /// <summary>The server recording key the agent encrypted to.</summary>
    public string KeyId { get; set; } = string.Empty;

    public long SizeBytes { get; set; }

    /// <summary>The end is missing: size limit, low disk space, a storage error, or the server stopped unexpectedly.</summary>
    public bool Truncated { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? EndedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
}
