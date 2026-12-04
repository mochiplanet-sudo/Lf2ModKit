using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace Lf2ModKit.App.Common;

public static class ClipboardHelper
{
    public static bool TrySetText(string text, int retryCount = 3, int retryDelayMs = 40)
    {
        if (text is null)
            return false;

        int attempts = Math.Max(1, retryCount);
        for (int i = 0; i < attempts; i++)
        {
            try
            {
                Clipboard.SetText(text);
                return true;
            }
            catch (ExternalException) when (i < attempts - 1)
            {
                Thread.Sleep(retryDelayMs);
            }
            catch (ExternalException)
            {
                return false;
            }
        }

        return false;
    }

    public static bool CopyWithFeedback(
        string text,
        Button? feedbackButton = null,
        string feedbackText = "已複製!",
        int durationMs = 1500)
    {
        if (!TrySetText(text))
            return false;

        if (feedbackButton is not null)
            SaveFeedbackHelper.ShowTemporaryFeedback(feedbackButton, feedbackText, durationMs, disableButton: false);

        return true;
    }
}