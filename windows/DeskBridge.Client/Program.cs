using Vortice.MediaFoundation;

namespace DeskBridge.Client;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);

        MediaFactory.MFStartup().CheckError();
        try
        {
            Application.Run(new MainForm(ParseAutoConnectTarget(args)));
        }
        finally
        {
            MediaFactory.MFShutdown();
        }
    }

    /// <summary>
    /// --connect &lt;IP[:ポート]|ホスト名&gt;（--connect=&lt;…&gt; 形式も可）を解釈する。
    /// 指定時は起動直後に発見を飛ばしてその相手へ自動接続する
    /// （統合テストと将来の自動接続用）。未指定・値なしは null。
    /// </summary>
    private static string? ParseAutoConnectTarget(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--connect" && i + 1 < args.Length
                && !string.IsNullOrWhiteSpace(args[i + 1]))
                return args[i + 1].Trim();
            if (args[i].StartsWith("--connect=", StringComparison.Ordinal))
            {
                string value = args[i]["--connect=".Length..].Trim();
                if (value.Length > 0)
                    return value;
            }
        }
        return null;
    }
}
