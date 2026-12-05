// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

namespace MKITS.SupportSuite.Agent.Linux.Platform;

/// <summary>H.264 Annex B byte streams (NAL units after 00 00 01 start codes).</summary>
internal static class AnnexB
{
    private const int NalTypeIdr = 5;

    /// <summary>Whether the access unit contains an IDR slice, i.e. can be decoded on its own.</summary>
    public static bool ContainsIdr(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                if ((data[i + 3] & 0x1F) == NalTypeIdr)
                {
                    return true;
                }

                i += 2;
            }
        }

        return false;
    }
}
