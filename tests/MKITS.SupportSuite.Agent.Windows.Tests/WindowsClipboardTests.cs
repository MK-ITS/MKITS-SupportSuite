// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Windows.Native;
using MKITS.SupportSuite.Agent.Windows.Platform;

namespace MKITS.SupportSuite.Agent.Windows.Tests;

/// <summary>On the real clipboard of the test machine.</summary>
[Collection(RealInputGroup.Name)]
public sealed class WindowsClipboardTests
{
    [Fact]
    public void Text_IsWrittenAndRead() => OnUiThread(() =>
    {
        var clipboard = new WindowsClipboard();
        Assert.True(WindowsClipboard.TrySetText("äß€ 1"));
        Assert.True(clipboard.TryGetText(out var text));
        Assert.Equal("äß€ 1", text);
        Assert.True(WindowsClipboard.TrySetText("2"));
        Assert.True(clipboard.TryGetText(out text));
        Assert.Equal("2", text);
        Assert.True(WindowsClipboard.TrySetText(string.Empty));
        Assert.True(clipboard.TryGetText(out text));
        Assert.Null(text);
    });

    [Theory]
    [InlineData("ExcludeClipboardContentFromMonitorProcessing", 1, true)]
    [InlineData("Clipboard Viewer Ignore", 1, true)]
    [InlineData("CanIncludeInClipboardHistory", 0, true)]
    [InlineData("CanUploadToCloudClipboard", 0, true)]
    [InlineData("CanIncludeInClipboardHistory", 1, false)]
    [InlineData("Some other format", 0, false)]
    public void Text_ThatIsMarkedAsSecret_CountsAsNone(string format, int value, bool secret) => OnUiThread(() =>
    {
        var data = new DataObject();
        data.SetText("P@ssw0rd");
        data.SetData(format, autoConvert: false, new MemoryStream(BitConverter.GetBytes(value)));
        Clipboard.SetDataObject(data, copy: true);

        Assert.True(new WindowsClipboard().TryGetText(out var text));

        Assert.Equal(secret ? null : "P@ssw0rd", text);
    });

    [Fact]
    public void Clipboard_HeldByAnotherProgram_IsReportedAsSuch()
    {
        OnUiThread(() => Assert.True(WindowsClipboard.TrySetText("before")));
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            Assert.True(NativeMethods.OpenClipboard(0));
            held.Set();
            release.Wait();
            _ = NativeMethods.CloseClipboard();
        });
        holder.Start();
        held.Wait();
        try
        {
            OnUiThread(() =>
            {
                Assert.False(new WindowsClipboard().TryGetText(out _));
                Assert.False(WindowsClipboard.TrySetText("after"));
            });
        }
        finally
        {
            release.Set();
            holder.Join();
        }

        OnUiThread(() =>
        {
            Assert.True(new WindowsClipboard().TryGetText(out var text));
            Assert.Equal("before", text);
        });
    }

    private static void OnUiThread(Action test)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                test();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
        {
            throw new InvalidOperationException(error.Message, error);
        }
    }
}
