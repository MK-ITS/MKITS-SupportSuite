// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using MKITS.SupportSuite.Agent.Windows.UI;

namespace MKITS.SupportSuite.Agent.Windows.Tests;

/// <summary>Questions to the end user always come back with an answer; without one, supporters' input stayed paused.</summary>
public sealed class QuestionFormTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60); // a first window takes long on a busy machine

    [Fact]
    public async Task AskAsync_WindowIsGone_IsNo()
    {
        Assert.False(await QuestionForm.AskAsync(_ => false, Create, owner: null, CancellationToken.None).WaitAsync(Limit));
    }

    [Fact]
    public async Task AskAsync_AlreadyCanceled_IsNoWithoutAsking()
    {
        var created = false;

        var answer = await QuestionForm.AskAsync(
            Run,
            () =>
            {
                created = true;
                return Create();
            },
            owner: null,
            new CancellationToken(canceled: true)).WaitAsync(Limit);

        Assert.False(answer);
        Assert.False(created);
    }

    [Fact]
    public async Task AskAsync_CanceledWhenTheWindowNeverRunsTheQuestion_IsNo()
    {
        // The window accepted the question and was closed before its message loop got to it.
        using var gone = new CancellationTokenSource();
        var asking = QuestionForm.AskAsync(_ => true, Create, owner: null, gone.Token);
        Assert.False(asking.IsCompleted);

        await gone.CancelAsync();

        Assert.False(await asking.WaitAsync(Limit));
    }

    [Fact]
    public async Task AskAsync_QuestionCannotBeShown_ReportsTheError()
    {
        var asking = QuestionForm.AskAsync(Run, () => throw new InvalidOperationException("no desktop"), owner: null, CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => asking.WaitAsync(Limit));
    }

    [Fact]
    public async Task AskAsync_CanceledWhileTheQuestionIsOpen_ClosesItAndIsNo()
    {
        using var gone = new CancellationTokenSource();
        var window = new TaskCompletionSource<Form>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            using var form = new Form { ShowInTaskbar = false };
            form.Shown += (_, _) => window.TrySetResult(form);
            Application.Run(form);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        var main = await window.Task.WaitAsync(Limit);
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        bool OnUi(Action action)
        {
            main.BeginInvoke(action);
            return true;
        }

        var asking = QuestionForm.AskAsync(
            OnUi,
            () =>
            {
                var question = Create();
                question.Shown += (_, _) => shown.TrySetResult();
                return question;
            },
            owner: null,
            gone.Token);
        await shown.Task.WaitAsync(Limit);
        Assert.False(asking.IsCompleted);

        await gone.CancelAsync();

        Assert.False(await asking.WaitAsync(Limit));
        main.BeginInvoke(main.Close);
        Assert.True(thread.Join(Limit));
    }

    private static QuestionForm Create() => new("Title", "Question?", "Yes", "No");

    private static bool Run(Action action)
    {
        action();
        return true;
    }
}
