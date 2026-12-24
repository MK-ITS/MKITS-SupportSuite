// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Common.Text;

namespace MKITS.SupportSuite.Common.Tests;

public sealed class DisplayTextTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData("\u0000\u202E", null)] // nothing visible left
    [InlineData("  PC-0815  ", "PC-0815")]
    [InlineData("PC-\r\nBcc: x", "PC-  Bcc: x")] // no line breaks (e-mail subject, log line)
    [InlineData("invoice\u202Efdp.exe", "invoice fdp.exe")] // no bidirectional override
    [InlineData("tag\U000E0041ged", "tag ged")] // format character outside the BMP
    [InlineData("Müller-PC 🙂", "Müller-PC 🙂")] // ordinary text and emoji stay
    public void Clean_RemovesControlAndFormatCharacters(string? input, string? expected) =>
        Assert.Equal(expected, DisplayText.Clean(input, 100));

    [Fact]
    public void Clean_CutsWithoutSplittingACharacter()
    {
        Assert.Equal("abcde", DisplayText.Clean("abcdefgh", 5));
        Assert.Equal("abcd", DisplayText.Clean("abcd🙂", 5)); // the emoji takes two UTF-16 units: not cut in half
        Assert.Equal("ab", DisplayText.Clean("ab   cdef", 4)); // no trailing space after the cut
        Assert.Equal(10, DisplayText.Clean(new string('x', 100_000), 10)!.Length);

        // Only the kept text counts: a long run of white space or removed characters before it does not hide it.
        Assert.Equal("PC-1", DisplayText.Clean(new string(' ', 100) + "PC-1", 100));
        Assert.Equal("PC-1", DisplayText.Clean(new string('\u202E', 500) + "PC-1", 100));
    }
}
