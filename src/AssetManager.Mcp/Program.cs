using System.Text;
using AssetManager.Core;

namespace AssetManager.Mcp;

internal static class Program
{
    private static int Main(string[] args)
    {
        string? root = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--root" && i + 1 < args.Length) root = args[++i];
        }
        root ??= Environment.GetEnvironmentVariable("ASSET_MANAGER_ROOT");
        root ??= ConfigStore.GetActiveRoot();

        if (string.IsNullOrWhiteSpace(root))
        {
            Console.Error.WriteLine("错误：尚未设置库根目录。请传入 --root <路径>，或先在桌面端 / amcli root <路径> 设置。");
            return 1;
        }
        if (!Directory.Exists(root))
        {
            Console.Error.WriteLine($"错误：库根目录不存在：{root}");
            return 1;
        }

        using var library = new AssetLibrary(root);
        try
        {
            var scan = library.SyncNow();
            Console.Error.WriteLine($"[asset-manager-mcp] 库根目录：{library.RootPath}；{scan.Message}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[asset-manager-mcp] 初始扫描失败：" + ex.Message);
        }
        library.StartWatching();

        var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var server = new McpServer(library);

        while (true)
        {
            string? line;
            try
            {
                line = stdin.ReadLine();
            }
            catch
            {
                break;
            }
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            var response = server.Handle(line);
            if (response is not null)
            {
                stdout.WriteLine(response);
                stdout.Flush();
            }
        }

        return 0;
    }
}
