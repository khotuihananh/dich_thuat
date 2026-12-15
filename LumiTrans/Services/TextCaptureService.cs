using System.Text;
using System.Windows.Automation;

namespace LumiTrans.Services;

public sealed class TextCaptureService
{
    private readonly SettingsService _settingsService;

    public TextCaptureService(SettingsService settingsService)
    {
        _settingsService = settingsService;
    }

    /// <summary>
    /// Captures highlighted text using two tiers:
    /// 1) Windows UI Automation TextPattern (zero clipboard side-effects).
    /// 2) Simulated Ctrl+C with clipboard backup &amp; restore.
    /// </summary>
    public async Task<string> CaptureSelectedTextAsync()
    {
        // Tier 1: Try UI Automation on STA-compatible or MTA call
        string uiaText = TryGetSelectionViaUia();
        if (!string.IsNullOrWhiteSpace(uiaText))
        {
            return uiaText.Trim().Normalize(NormalizationForm.FormC);
        }

        // Tier 2: Clipboard backup -> Ctrl+C -> Read -> Restore
        return await CaptureViaClipboardAsync();
    }

    private static string TryGetSelectionViaUia()
    {
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused == null) return string.Empty;

            if (focused.TryGetCurrentPattern(TextPattern.Pattern, out object? patternObj) &&
                patternObj is TextPattern textPattern)
            {
                var ranges = textPattern.GetSelection();
                if (ranges != null && ranges.Length > 0)
                {
                    var sb = new StringBuilder();
                    foreach (var range in ranges)
                    {
                        string t = range.GetText(-1);
                        if (!string.IsNullOrEmpty(t))
                            sb.AppendLine(t);
                    }
                    return sb.ToString().Trim();
                }
            }
        }
        catch
        {
            // Some apps throw ElementNotAvailableException or COMException on UIA
        }

        return string.Empty;
    }

    private async Task<string> CaptureViaClipboardAsync()
    {
        string? backupText = null;
        bool hasBackupText = false;
        uint seqBefore = NativeMethods.GetClipboardSequenceNumber();

        await RunOnStaThreadAsync(() =>
        {
            try
            {
                if (System.Windows.Clipboard.ContainsText())
                {
                    backupText = System.Windows.Clipboard.GetText();
                    hasBackupText = true;
                }
            }
            catch { /* clipboard busy */ }
        });

        // Release any lingering modifier keys, then simulate Ctrl + C
        await ReleaseModifiersIfNeededAsync();
        SendCtrlC();

        // Wait up to 280ms for target app to update clipboard
        bool updated = false;
        for (int i = 0; i < 14; i++)
        {
            await Task.Delay(20);
            if (NativeMethods.GetClipboardSequenceNumber() != seqBefore)
            {
                updated = true;
                break;
            }
        }

        string captured = string.Empty;
        if (updated)
        {
            await RunOnStaThreadAsync(() =>
            {
                try
                {
                    if (System.Windows.Clipboard.ContainsText())
                        captured = System.Windows.Clipboard.GetText();
                }
                catch { /* clipboard locked by another process */ }
            });
        }

        // Restore previous text clipboard if configured
        if (_settingsService.Current.RestoreClipboardAfterCapture && hasBackupText && backupText != null)
        {
            await Task.Delay(30);
            await RunOnStaThreadAsync(() =>
            {
                try
                {
                    System.Windows.Clipboard.SetText(backupText);
                }
                catch { /* ignore */ }
            });
        }

        return string.IsNullOrWhiteSpace(captured)
            ? string.Empty
            : captured.Trim().Normalize(NormalizationForm.FormC);
    }

    private static async Task ReleaseModifiersIfNeededAsync()
    {
        var releases = new List<NativeMethods.INPUT>();
        int[] modifierVks = { NativeMethods.VK_LMENU, NativeMethods.VK_RMENU, NativeMethods.VK_LSHIFT, NativeMethods.VK_RSHIFT, NativeMethods.VK_LWIN, NativeMethods.VK_RWIN };
        foreach (int vk in modifierVks)
        {
            if (NativeMethods.IsKeyDown(vk))
            {
                releases.Add(MakeKeyInput((ushort)vk, keyUp: true));
            }
        }

        if (releases.Count > 0)
        {
            NativeMethods.SendInput((uint)releases.Count, releases.ToArray(), NativeMethods.INPUT.Size);
            await Task.Delay(15);
        }
    }

    private static void SendCtrlC()
    {
        var inputs = new[]
        {
            MakeKeyInput(NativeMethods.VK_LCONTROL, keyUp: false),
            MakeKeyInput(NativeMethods.VK_C, keyUp: false),
            MakeKeyInput(NativeMethods.VK_C, keyUp: true),
            MakeKeyInput(NativeMethods.VK_LCONTROL, keyUp: true)
        };
        NativeMethods.SendInput((uint)inputs.Length, inputs, NativeMethods.INPUT.Size);
    }

    private static NativeMethods.INPUT MakeKeyInput(ushort vk, bool keyUp)
    {
        return new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            U = new NativeMethods.InputUnion
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = vk,
                    dwFlags = keyUp ? NativeMethods.KEYEVENTF_KEYUP : 0,
                    dwExtraInfo = InputHookService.GetInjectedTag()
                }
            }
        };
    }

    private static Task RunOnStaThreadAsync(Action action)
    {
        if (System.Windows.Application.Current?.Dispatcher is { } dispatcher)
        {
            return dispatcher.InvokeAsync(action).Task;
        }

        var tcs = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                action();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }
}
