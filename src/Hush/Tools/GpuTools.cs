using System.Runtime.InteropServices;

namespace Hush;

// Performance > GPU & Shaders: the graphics shader caches (DirectX, NVIDIA, AMD, Intel) and a graphics driver restart.
// The caches are NOT a second cleaner: their locations live in CleanupEngine.DefaultTargets() like every other cleanup rule (categories
// DirectX, NvidiaShader, GpuShader). This tool scans only those targets with the engine and cleans through CleanupEngine.Clean, so every
// delete gets the engine's re-checks (exclusive handle, final path, links, age) and lands in the audit log.

internal sealed record ShaderCacheInfo(string Id, string Vendor, string Name, string FolderPath, long Bytes, int FileCount)
{
    // The engine's items behind this row (empty in test fakes); cleaning passes exactly these back to the engine.
    internal IReadOnlyList<CleanupItem> Items { get; init; } = [];
}

internal sealed record ShaderClearResult(int DeletedFiles, int SkippedFiles, long FreedBytes, string Message);

internal interface IGpuToolsSystem
{
    Task<IReadOnlyList<ShaderCacheInfo>> ScanCachesAsync(CancellationToken token);
    Task<ShaderClearResult> ClearCachesAsync(IReadOnlyList<ShaderCacheInfo> selected, CancellationToken token);
    Task<bool> RestartGraphicsDriverAsync(CancellationToken token);
}

internal sealed class RealGpuToolsSystem(CleanupEngine engine) : IGpuToolsSystem
{
    internal static readonly string[] ShaderCategories = ["DirectX", "NvidiaShader", "GpuShader"];

    internal static bool IsShaderTarget(CleanupTarget target) => target.Category is { } category && ShaderCategories.Contains(category);

    public Task<IReadOnlyList<ShaderCacheInfo>> ScanCachesAsync(CancellationToken token) =>
        Task.Run(() => Scan(engine, token), token);

    public Task<ShaderClearResult> ClearCachesAsync(IReadOnlyList<ShaderCacheInfo> selected, CancellationToken token) =>
        Task.Run(() => Clear(engine, selected, token), token);

    public Task<bool> RestartGraphicsDriverAsync(CancellationToken token) =>
        Task.Run(() => SendGraphicsResetHotkey(), token);

    // One row per cache folder, largest first.
    internal static IReadOnlyList<ShaderCacheInfo> Scan(CleanupEngine engine, CancellationToken token)
    {
        var result = engine.Scan(null, token, new ScanOptions(IsShaderTarget, Background: true));
        if (result.Stopped) return [];
        return result.Items
            .GroupBy(item => item.Root, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var items = group.ToList();
                string name = items[0].Group;
                string vendor = name.StartsWith("NVIDIA", StringComparison.OrdinalIgnoreCase) ? "NVIDIA"
                    : name.StartsWith("AMD", StringComparison.OrdinalIgnoreCase) ? "AMD"
                    : name.StartsWith("Intel", StringComparison.OrdinalIgnoreCase) ? "Intel" : "DirectX";
                string folder = System.IO.Path.GetFileName(group.Key.TrimEnd('\\'));
                return new ShaderCacheInfo(group.Key, vendor, $"{name} ({folder})", group.Key, items.Sum(item => item.Bytes), items.Count) { Items = items };
            })
            .OrderByDescending(cache => cache.Bytes)
            .ToList();
    }

    internal static ShaderClearResult Clear(CleanupEngine engine, IReadOnlyList<ShaderCacheInfo> selected, CancellationToken token)
    {
        var items = selected.SelectMany(cache => cache.Items).ToList();
        if (items.Count == 0) return new(0, 0, 0, "Nothing to clear.");
        var done = engine.Clean(items, null, token);
        string msg = done.Skipped == 0
            ? $"Cleared {done.Deleted:N0} shader cache files ({InstalledProgram.FormatBytes(done.Bytes)} freed)."
            : $"Cleared {done.Deleted:N0} files ({InstalledProgram.FormatBytes(done.Bytes)} freed); {done.Skipped:N0} in use or changed were left alone.";
        return new(done.Deleted, done.Skipped, done.Bytes, msg);
    }

    private static bool SendGraphicsResetHotkey()
    {
        const ushort VkLWin = 0x5B, VkLControl = 0xA2, VkLShift = 0xA0, VkB = 0x42;
        const uint KeyUp = 0x0002;
        INPUT[] inputs =
        [
            Key(VkLWin, 0), Key(VkLControl, 0), Key(VkLShift, 0), Key(VkB, 0),
            Key(VkB, KeyUp), Key(VkLShift, KeyUp), Key(VkLControl, KeyUp), Key(VkLWin, KeyUp)
        ];
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        return sent == inputs.Length;
    }

    private static INPUT Key(ushort vk, uint flags) => new()
    {
        type = 1,
        ki = new KEYBDINPUT { wVk = vk, dwFlags = flags }
    };

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public KEYBDINPUT ki;
        private readonly long pad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }
}
