using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Hush;

// Where Windows' own tools live. Hush always starts them by their full path: a bare name ("sc.exe") makes Windows look in Hush's own folder and the current
// folder first, so a planted file there would run with Hush's rights (administrator, when the person chose that).
internal static class WindowsTool
{
    internal static string System32 => Environment.GetFolderPath(Environment.SpecialFolder.System);
    internal static string WindowsFolder => Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    // A tool in System32, e.g. In("sc.exe") or In(@"WindowsPowerShell\v1.0\powershell.exe").
    internal static string In(string relative) => Path.Combine(System32, relative);

    internal static string PowerShell => In(@"WindowsPowerShell\v1.0\powershell.exe");
    internal static string Explorer => Path.Combine(WindowsFolder, "explorer.exe");
}

internal enum ToolEnd { Exited, TimedOut, Canceled }

internal sealed record ToolResult(int ExitCode, string Output, string Error, ToolEnd End)
{
    internal bool Exited => End == ToolEnd.Exited;
}

// What to start and how. File must be a full path; Arguments (one entry per argument, quoted by .NET) is preferred, CommandLine is for the few callers that
// hand over a ready command line (reg.exe's quoted key and file pairs, PowerShell's -Command text).
internal sealed class ToolStart
{
    internal required string File { get; init; }
    internal IReadOnlyList<string>? Arguments { get; init; }
    internal string? CommandLine { get; init; }
    internal TimeSpan Limit { get; init; } = TimeSpan.FromSeconds(30);
    // Output decoding, chosen per tool: null keeps .NET's default; Decode reads raw bytes and decodes them itself (tools that answer in UTF-16 or UTF-8).
    internal Encoding? OutputEncoding { get; init; }
    internal Func<byte[], string>? Decode { get; init; }
    // Gives the tool an empty, closed input so it can never wait for a key press.
    internal bool CloseInput { get; init; }
}

// The ONE way Hush runs a Windows tool: full path only, hidden window, both outputs read at once (a full pipe can never block the wait), a time limit,
// cancellation, and the tool (with anything it started) ended when either runs out. Start failures (Win32Exception, IOException) reach the caller.
internal static class ToolRunner
{
    internal static ToolResult Run(ToolStart start, CancellationToken token = default)
    {
        using var process = Begin(start);
        var (output, error) = Read(process, start);
        using var stop = token.Register(() => Kill(process));
        bool exited = process.WaitForExit(Milliseconds(start.Limit));
        if (!exited) Kill(process);
        return Finish(process, output, error, exited, token).GetAwaiter().GetResult();
    }

    internal static async Task<ToolResult> RunAsync(ToolStart start, CancellationToken token = default)
    {
        using var process = Begin(start);
        var (output, error) = Read(process, start);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (start.Limit != Timeout.InfiniteTimeSpan) limit.CancelAfter(start.Limit);
        bool exited = true;
        try { await process.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { exited = false; Kill(process); }
        return await Finish(process, output, error, exited, token).ConfigureAwait(false);
    }

    private static Process Begin(ToolStart start)
    {
        if (!Path.IsPathFullyQualified(start.File)) throw new ArgumentException("A Windows tool must be started by its full path.", nameof(start));
        var info = new ProcessStartInfo(start.File)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = start.CloseInput,
        };
        if (start.Decode == null && start.OutputEncoding != null) { info.StandardOutputEncoding = start.OutputEncoding; info.StandardErrorEncoding = start.OutputEncoding; }
        if (start.Arguments != null) foreach (string argument in start.Arguments) info.ArgumentList.Add(argument);
        else if (start.CommandLine != null) info.Arguments = start.CommandLine;
        var process = Process.Start(info) ?? throw new IOException("Windows did not start " + Path.GetFileName(start.File) + ".");
        if (start.CloseInput) process.StandardInput.Close();
        return process;
    }

    private static (Task<string> Output, Task<string> Error) Read(Process process, ToolStart start)
    {
        if (start.Decode is { } decode)
            return (Bytes(process.StandardOutput.BaseStream, decode), Bytes(process.StandardError.BaseStream, decode));
        return (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
    }

    private static async Task<string> Bytes(Stream stream, Func<byte[], string> decode)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer).ConfigureAwait(false);
        return decode(buffer.ToArray());
    }

    // After the tool ended (or was ended), what it printed. The reads finish when the pipes close; a stray child that keeps them open is waited for 2 s at most.
    private static async Task<ToolResult> Finish(Process process, Task<string> output, Task<string> error, bool exited, CancellationToken token)
    {
        var both = Task.WhenAll(output, error);
        await Task.WhenAny(both, Task.Delay(exited ? Timeout.Infinite : 2000)).ConfigureAwait(false);
        string Text(Task<string> read) => read.IsCompletedSuccessfully ? read.Result : "";
        var end = !exited ? (token.IsCancellationRequested ? ToolEnd.Canceled : ToolEnd.TimedOut) : token.IsCancellationRequested ? ToolEnd.Canceled : ToolEnd.Exited;
        int code = end == ToolEnd.Exited ? process.ExitCode : -1;
        return new ToolResult(code, Text(output), Text(error), end);
    }

    private static void Kill(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }   // it already ended
        catch (Win32Exception) { }               // Windows refused (it is ending anyway)
    }

    private static int Milliseconds(TimeSpan limit) => limit == Timeout.InfiniteTimeSpan ? Timeout.Infinite : (int)Math.Min(int.MaxValue, limit.TotalMilliseconds);

    // reg.exe exports, imports and saves exactly what Registry Editor does; it runs hidden and is never used for cleaning. -1 when it could not run or
    // did not finish in time.
    internal static int Reg(string verb, string arguments, TimeSpan limit)
    {
        try
        {
            var result = Run(new ToolStart { File = WindowsTool.In("reg.exe"), CommandLine = verb + " " + arguments, Limit = limit });
            return result.Exited ? result.ExitCode : -1;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException) { return -1; }
    }
}
