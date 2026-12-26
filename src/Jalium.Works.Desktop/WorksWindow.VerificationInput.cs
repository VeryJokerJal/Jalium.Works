#if WORKS_VERIFY_EDITOR_LIFETIME || WORKS_VERIFY_WORD_TYPOGRAPHY || WORKS_VERIFY_SERVICE_RECOVERY
using System.Diagnostics;
using System.Globalization;

namespace Jalium.Works.Desktop;

public partial class WorksWindow
{
    private async Task SendVerificationKeysAsync(string key)
    {
        var shortcut = new ProcessStartInfo("xdotool") { UseShellExecute = false };
        shortcut.ArgumentList.Add("windowfocus");
        shortcut.ArgumentList.Add("--sync");
        shortcut.ArgumentList.Add(((nuint)Handle).ToString(CultureInfo.InvariantCulture));
        shortcut.ArgumentList.Add("key");
        shortcut.ArgumentList.Add("--clearmodifiers");
        shortcut.ArgumentList.Add(key);
        using var input = Process.Start(shortcut) ?? throw new InvalidOperationException($"Could not send {key} to the editor.");
        await input.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(6));
        if (input.ExitCode != 0) throw new InvalidOperationException($"{key} did not reach the editor.");
    }
}
#endif
