using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Lf2ModKit.App.Common;

public static class SaveFeedbackHelper
{
    private sealed class ButtonFeedbackState
    {
        public object? OriginalContent { get; set; }
        public bool OriginalIsEnabled { get; set; }
        public DispatcherTimer? Timer { get; set; }
    }

    private static readonly ConditionalWeakTable<Button, ButtonFeedbackState> States = new();

    public static void ShowSavedFeedback(Button button, string feedbackText = "已儲存!", int durationMs = 2400) =>
        ShowTemporaryFeedback(button, feedbackText, durationMs, disableButton: true);

    public static void ShowTemporaryFeedback(Button button, string feedbackText, int durationMs, bool disableButton)
    {
        ArgumentNullException.ThrowIfNull(button);

        var state = States.GetOrCreateValue(button);

        if (state.Timer is not null)
        {
            state.Timer.Stop();
        }
        else
        {
            state.OriginalContent = button.Content;
            state.OriginalIsEnabled = button.IsEnabled;
        }

        button.Content = feedbackText;
        if (disableButton)
            button.IsEnabled = false;

        var timer = new DispatcherTimer(DispatcherPriority.Normal, button.Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(100, durationMs))
        };

        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (States.TryGetValue(button, out var current) && ReferenceEquals(current.Timer, timer))
            {
                button.Content = current.OriginalContent;
                if (disableButton)
                    button.IsEnabled = current.OriginalIsEnabled;
                States.Remove(button);
            }
        };

        state.Timer = timer;
        timer.Start();
    }

    public static bool OpenOutputLocation(string path, bool selectFile = true)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            var fullPath = Path.GetFullPath(path);

            if (selectFile && File.Exists(fullPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"")
                {
                    UseShellExecute = true
                });
                return true;
            }

            if (Directory.Exists(fullPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{fullPath}\"")
                {
                    UseShellExecute = true
                });
                return true;
            }

            var parentDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{parentDir}\"")
                {
                    UseShellExecute = true
                });
                return true;
            }

            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }
}