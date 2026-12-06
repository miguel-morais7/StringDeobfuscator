using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace StringDeobfuscator;

public partial class App : Application
{
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    private const int AttachParentProcess = -1;

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length == 0)
        {
            // GUI mode
            base.OnStartup(e);
            new MainWindow().Show();
            return;
        }

        // Headless mode: each argument is a DLL file or a directory of DLLs.
        // Output goes to <app-dir>/deobfuscated/ unless --out <dir> is given.
        // Mirrors the contract documented in README.md / CLAUDE.md.
        string? outDir = null;
        var inputs = new List<string>();
        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i] is "--out" or "-o" && i + 1 < e.Args.Length)
                outDir = e.Args[++i];
            else
                inputs.Add(e.Args[i]);
        }

        AttachConsole(AttachParentProcess); // reuse the parent console, if launched from one
        var sb = new StringBuilder();
        int exitCode = 0;
        try
        {
            outDir ??= Path.Combine(AppContext.BaseDirectory, "deobfuscated");
            Directory.CreateDirectory(outDir);
            foreach (var input in inputs)
            {
                if (Directory.Exists(input))
                {
                    foreach (var dll in Directory.GetFiles(input, "*.dll"))
                        DeobfuscateOne(dll, outDir, sb, ref exitCode);
                }
                else if (File.Exists(input))
                {
                    DeobfuscateOne(input, outDir, sb, ref exitCode);
                }
                else
                {
                    sb.AppendLine($"Not found: {input}");
                    exitCode = 2;
                }
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"ERROR: {ex.Message}");
            exitCode = 1;
        }

        Console.Out.Write(sb.ToString());
        Console.Out.Flush();
        Shutdown(exitCode);
    }

    private static void DeobfuscateOne(string dllPath, string outDir, StringBuilder sb, ref int exitCode)
    {
        try
        {
            var outputPath = Path.Combine(outDir, Path.GetFileName(dllPath));
            var result = Deobfuscator.Deobfuscate(dllPath, outputPath);
            sb.AppendLine($"{Path.GetFileName(dllPath)}: {result.PatchCount} strings patched, " +
                          $"{result.ResourcesRemoved} resources removed, {result.ObfuscatorTypeCount} obfuscator types " +
                          $"-> {outputPath}");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"{Path.GetFileName(dllPath)}: FAILED: {ex.Message}");
            exitCode = 1;
        }
    }
}
