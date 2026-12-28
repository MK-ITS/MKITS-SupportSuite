// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Xml.Linq;

namespace MKITS.SupportSuite.Server.Tests.Deploy;

/// <summary>
/// Every UI text exists in English and German, with the same placeholders (AGENTS.md: UI texts EN + DE). A missing
/// German text falls back to English silently; a missing placeholder throws a FormatException when the text is shown.
/// The agents' and the desktop viewer's resources had no such check.
/// </summary>
public sealed class ResourceParityTests
{
    public static TheoryData<string> ResourceFiles => new()
    {
        "src/Server/MKITS.SupportSuite.Server/Resources/SharedResource",
        "src/Agent/MKITS.SupportSuite.Agent.Windows/Resources/Strings",
        "src/Agent/MKITS.SupportSuite.Agent.Linux/Resources/Strings",
        "src/Viewer/desktop/MKITS.SupportSuite.Viewer.Desktop/Resources/Strings",
    };

    [Theory]
    [MemberData(nameof(ResourceFiles))]
    public void EnglishAndGerman_HaveTheSameTexts_AndPlaceholders(string baseName)
    {
        var english = Load(baseName + ".resx");
        var german = Load(baseName + ".de.resx");

        var missing = english.Keys.Except(german.Keys).Order(StringComparer.Ordinal).ToList();
        var extra = german.Keys.Except(english.Keys).Order(StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0, $"no German text: {string.Join(", ", missing)}");
        Assert.True(extra.Count == 0, $"no English text: {string.Join(", ", extra)}");

        var mismatched = english.Keys
            .Where(key => !Placeholders(english[key]).SetEquals(Placeholders(german[key])))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.True(mismatched.Count == 0, $"different placeholders: {string.Join(", ", mismatched)}");
    }

    private static Dictionary<string, string> Load(string relativePath)
    {
        var document = XDocument.Load(Path.Combine(RepositoryRoot(), relativePath));
        return document.Root!.Elements("data").ToDictionary(
            data => (string)data.Attribute("name")!,
            data => (string?)data.Element("value") ?? string.Empty,
            StringComparer.Ordinal);
    }

    /// <summary>The indices of <c>{0}</c>, <c>{1:N0}</c> … in a format string (<c>{{</c> is a literal brace).</summary>
    private static HashSet<int> Placeholders(string text)
    {
        var found = new HashSet<int>();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '{')
            {
                continue;
            }

            if (i + 1 < text.Length && text[i + 1] == '{')
            {
                i++;
                continue;
            }

            var end = i + 1;
            while (end < text.Length && char.IsAsciiDigit(text[end]))
            {
                end++;
            }

            if (end > i + 1 && end < text.Length && text[end] is '}' or ':' or ',')
            {
                found.Add(int.Parse(text.AsSpan(i + 1, end - i - 1), System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        return found;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "MKITS.SupportSuite.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
