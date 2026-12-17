// IHelperUserInterface with WinForms: consent dialogs (ConsentForm, opened on the UI thread, answered when it closes) and
// toasts (NotifyIcon.ShowBalloonTip). Work from the pipe's background task is marshalled to the UI thread through a
// hidden control. A dialog still open when its request is cancelled (the pipe closed) is closed as "Not now".
using Itcc.Shared.Helper;

namespace Itcc.Helper;

internal sealed class WinFormsUserInterface(Control ui, NotifyIcon tray) : IHelperUserInterface
{
    public Task<string> AskConsentAsync(string title, string text, TimeSpan timeout, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        ConsentForm? form = null;
        ui.BeginInvoke(() =>
        {
            form = new ConsentForm(title, text, timeout);
            form.FormClosed += (_, _) =>
            {
                answer.TrySetResult(form.Answer);
                form.Dispose();
            };
            form.Show();
            form.Activate();
        });
        ct.Register(() =>
        {
            answer.TrySetCanceled(ct);
            if (!ui.IsDisposed) ui.BeginInvoke(() => form?.Close());
        });
        return answer.Task;
    }

    public void Notify(string title, string text)
    {
        if (ui.IsDisposed) return;
        ui.BeginInvoke(() => tray.ShowBalloonTip(10_000, title, text, ToolTipIcon.Info));
    }
}
