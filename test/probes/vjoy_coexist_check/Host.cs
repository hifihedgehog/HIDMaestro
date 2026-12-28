// The host part: starts Windows Sandbox with wsb.exe, which opens no window,
// runs this program's self-contained copy inside it, and keeps what it wrote.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;

internal static class Host
{
    static readonly string IdFile = Path.Combine(Path.GetTempPath(), "HIDMaestro_vjoy_coexist_check.sandbox");

    internal static int Run(string part, string files, string results)
    {
        Directory.CreateDirectory(results);
        string wsb = FindOnPath("wsb.exe") ?? throw new FileNotFoundException("wsb.exe");
        string probe = AppContext.BaseDirectory.TrimEnd('\\');
        string? id = null;
        var all = Stopwatch.StartNew();
        try
        {
            if (File.Exists(IdFile))
            {
                string left = File.ReadAllText(IdFile).Trim();
                if (left.Length > 0) Exec(wsb, 120_000, "stop", "--id", left);
                File.Delete(IdFile);
            }
            string mapped = Folder(probe, @"C:\probe", true) + Folder(files, @"C:\files", true) + Folder(results, @"C:\results", false);
            string config = "<Configuration><Networking>Disable</Networking><MappedFolders>" + mapped + "</MappedFolders></Configuration>";
            var started = Exec(wsb, 120_000, "start", "--config", config, "--raw");
            id = JsonString(started.Output, "Id");
            if (id == null) { Console.WriteLine("no sandbox: " + started.Output.Trim()); return 2; }
            File.WriteAllText(IdFile, id);
            Console.WriteLine($"sandbox {id} started at {all.Elapsed.TotalSeconds:F1} s");
            var sw = Stopwatch.StartNew();
            bool ready = false;
            while (!ready && sw.ElapsedMilliseconds < 120_000)
            {
                var hello = Exec(wsb, 60_000, "exec", "--id", id, "-c", "cmd.exe /c exit 0", "-r", "System", "--raw");
                ready = JsonInt(hello.Output, "ExitCode") == 0;
                if (!ready) Thread.Sleep(250);
            }
            Console.WriteLine($"first command at {all.Elapsed.TotalSeconds:F1} s, ready {ready}");
            if (!ready) return 2;
            var ran = Exec(wsb, 600_000, "exec", "--id", id, "-c", $@"C:\probe\VJoyCoexistCheck.exe --in {part} C:\results", "-r", "System", "--raw");
            Console.WriteLine($"part {part} ended at {all.Elapsed.TotalSeconds:F1} s, exit {JsonInt(ran.Output, "ExitCode")?.ToString() ?? ran.Output.Trim()}");
            return JsonInt(ran.Output, "ExitCode") ?? 3;
        }
        finally
        {
            if (id != null) Exec(wsb, 120_000, "stop", "--id", id);
            try { File.Delete(IdFile); } catch { }
            Console.WriteLine($"sandbox stopped at {all.Elapsed.TotalSeconds:F1} s");
        }
    }

    static string Folder(string host, string inside, bool readOnly) =>
        $"<MappedFolder><HostFolder>{System.Security.SecurityElement.Escape(host)}</HostFolder><SandboxFolder>{inside}</SandboxFolder><ReadOnly>{(readOnly ? "true" : "false")}</ReadOnly></MappedFolder>";

    internal static (int Exit, string Output) Exec(string exe, int timeoutMs, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (string a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs)) { try { p.Kill(entireProcessTree: true); } catch { } return (-1, "timed out"); }
        return (p.ExitCode, o.Result + e.Result);
    }

    static string? JsonString(string json, string name)
    {
        try { using var d = JsonDocument.Parse(json[json.IndexOf('{')..]); return d.RootElement.TryGetProperty(name, out var v) ? v.GetString() : null; }
        catch { return null; }
    }

    static int? JsonInt(string json, string name)
    {
        try { using var d = JsonDocument.Parse(json[json.IndexOf('{')..]); return d.RootElement.TryGetProperty(name, out var v) && v.TryGetInt32(out int i) ? i : null; }
        catch { return null; }
    }

    static string? FindOnPath(string exe)
    {
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            try { string p = Path.Combine(dir.Trim(), exe); if (File.Exists(p)) return p; } catch { }
        string apps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", exe);
        return File.Exists(apps) ? apps : null;
    }
}
