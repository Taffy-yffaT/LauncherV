using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace LauncherVI.Engine;

/// <summary>
/// Read-only inventory of the display adapters in this machine. Unlike
/// LauncherGpuVendors.Detect (which collapses to one preferred brand for
/// the repository filter, this keeps every adapter so a laptop with integrated and
/// discrete graphics (or two discrete cards) can still pick a compatible build.
/// </summary>
internal static class LauncherGpuInventory
{
    private const string DisplayClassKey =
        @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    private static readonly string[] VirtualMarkers =
    [
        "Virtual", "Remote", "Basic Display", "Basic Render", "Indirect Display",
        "GameViewer", "Parsec", "Sunshine", "Spacedesk", "IddCx",
    ];

    private static readonly object Gate = new();
    private static IReadOnlyList<GpuAdapter>? _cached;

    /// <summary>Every non-virtual adapter, deduplicated. Unknown values stay empty.</summary>
    internal static IReadOnlyList<GpuAdapter> Detect(bool refresh = false)
    {
        lock (Gate)
        {
            if (_cached is not null && !refresh)
                return _cached;
            _cached = Read();
            return _cached;
        }
    }

    private static IReadOnlyList<GpuAdapter> Read()
    {
        var found = new List<GpuAdapter>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using RegistryKey? root = Registry.LocalMachine.OpenSubKey(DisplayClassKey);
            if (root is null)
                return [];
            foreach (string name in root.GetSubKeyNames())
            {
                if (name.Length != 4 || !name.All(char.IsAsciiDigit))
                    continue;
                using RegistryKey? adapter = root.OpenSubKey(name);
                if (adapter is null)
                    continue;
                string description = string.Join(' ',
                    (adapter.GetValue("DriverDesc") as string ?? string.Empty).Trim(),
                    (adapter.GetValue("ProviderName") as string ?? string.Empty).Trim());
                GpuAdapter parsed = Classify(description);
                if (parsed.Vendor.Length == 0)
                    continue;
                if (!seen.Add($"{parsed.Vendor}|{parsed.Model}|{parsed.Name}"))
                    continue;
                found.Add(parsed);
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException
                                          or PlatformNotSupportedException or System.Security.SecurityException)
        {
            LauncherLog.Write("gpu", $"读取显卡清单失败：{error.Message}");
        }
        return found.OrderBy(adapter => Array.IndexOf(RepositoryBuildMatcher.VendorOrder, adapter.Vendor))
            .ThenBy(adapter => adapter.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Turns a driver description into vendor / model / architecture. Everything that
    /// cannot be read confidently stays empty; the matcher then falls back to vendor
    /// or an unrestricted build instead of guessing an architecture.
    /// </summary>
    internal static GpuAdapter Classify(string description)
    {
        string text = description ?? string.Empty;
        if (text.Length == 0 || VirtualMarkers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            return new GpuAdapter(string.Empty, string.Empty, string.Empty, string.Empty);

        string vendor = Vendor(text);
        string model = Model(text, vendor);
        return new GpuAdapter(vendor, model, Architecture(text, vendor), model.Length > 0 ? model : text.Trim());
    }

    private static string Vendor(string text)
    {
        if (text.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)) return "Nvidia";
        if (text.Contains("Advanced Micro Devices", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("ATI Technologies", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("AMD", StringComparison.OrdinalIgnoreCase)) return "AMD";
        if (text.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Arc", StringComparison.OrdinalIgnoreCase)) return "Intel";
        return string.Empty;
    }

    private static string Model(string text, string vendor)
    {
        if (vendor == "Nvidia")
        {
            Match rtx = Regex.Match(text, @"RTX\s*(?<series>[2345])\d{3}", RegexOptions.IgnoreCase);
            if (rtx.Success) return $"GeForce RTX {rtx.Groups["series"].Value}0";
            Match gtx = Regex.Match(text, @"GTX\s*(?<series>1[06])\d{2}", RegexOptions.IgnoreCase);
            if (gtx.Success) return $"GeForce GTX {gtx.Groups["series"].Value}";
        }
        if (vendor == "AMD")
        {
            Match radeon = Regex.Match(text, @"RX\s*(?<model>\d{4}(?:\s*(?:XTX|XT|GRE|M))?)", RegexOptions.IgnoreCase);
            if (radeon.Success) return $"Radeon RX {radeon.Groups["model"].Value.ToUpperInvariant()}";
        }
        if (vendor == "Intel")
        {
            Match arc = Regex.Match(text, @"Arc(?:\(TM\)|\(R\)|\s)*(?<model>[AB]\d{3})", RegexOptions.IgnoreCase);
            if (arc.Success) return $"Intel Arc {arc.Groups["model"].Value.ToUpperInvariant()}";
        }
        return string.Empty;
    }

    private static string Architecture(string text, string vendor)
    {
        if (vendor == "Nvidia")
        {
            Match rtx = Regex.Match(text, @"RTX\s*(?<series>[2345])\d{3}", RegexOptions.IgnoreCase);
            if (rtx.Success)
            {
                return rtx.Groups["series"].Value switch
                {
                    "2" => "Turing",
                    "3" => "Ampere",
                    "4" => "Ada",
                    "5" => "Blackwell",
                    _ => string.Empty,
                };
            }
            if (Regex.IsMatch(text, @"GTX\s*16\d{2}", RegexOptions.IgnoreCase)) return "Turing";
            if (Regex.IsMatch(text, @"GTX\s*10\d{2}", RegexOptions.IgnoreCase)) return "Pascal";
        }
        if (vendor == "AMD")
        {
            Match radeon = Regex.Match(text, @"RX\s*(?<series>\d)\d{3}", RegexOptions.IgnoreCase);
            if (radeon.Success)
            {
                return radeon.Groups["series"].Value switch
                {
                    "9" => "RDNA 4",
                    "7" => "RDNA 3",
                    "6" => "RDNA 2",
                    "5" => "RDNA",
                    _ => string.Empty,
                };
            }
        }
        if (vendor == "Intel")
        {
            if (Regex.IsMatch(text, @"Arc(?:\(TM\)|\(R\)|\s)*A\d{3}", RegexOptions.IgnoreCase)) return "Alchemist";
            if (Regex.IsMatch(text, @"Arc(?:\(TM\)|\(R\)|\s)*B\d{3}", RegexOptions.IgnoreCase)) return "Battlemage";
        }
        return string.Empty;
    }

    /// <summary>One-line summary for the UI: "NVIDIA GeForce RTX 40 · Ada".</summary>
    internal static string Describe(IReadOnlyList<GpuAdapter> adapters)
    {
        if (adapters.Count == 0)
            return string.Empty;
        return string.Join(" / ", adapters.Select(adapter =>
            adapter.Architecture.Length > 0 ? $"{adapter.Name} · {adapter.Architecture}" : adapter.Name));
    }

    internal static bool HasVendor(string vendor, IReadOnlyList<GpuAdapter>? adapters = null) =>
        (adapters ?? Detect()).Any(a => string.Equals(a.Vendor, vendor, StringComparison.OrdinalIgnoreCase));

    internal static bool HasArchitecture(string arch, IReadOnlyList<GpuAdapter>? adapters = null) =>
        (adapters ?? Detect()).Any(a => string.Equals(a.Architecture, arch, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 仅返回本地化提示键，绝不禁用选项或修改参数透传。
    /// 显卡识别不到（列表为空）时不给误报。
    /// </summary>
    internal static string? DlssAdvisoryKey(string? dlss, IReadOnlyList<GpuAdapter>? adapters = null)
    {
        var list = adapters ?? Detect();
        if (list.Count == 0 || string.IsNullOrEmpty(dlss) || string.Equals(dlss, "off", StringComparison.OrdinalIgnoreCase))
            return null;
        return HasVendor("Nvidia", list) ? null : "launchParamsDlssNonNvidiaHint";
    }

    /// <summary>
    /// 仅返回帧生成方式的兼容性提示键，绝不拦截参数下发。
    /// </summary>
    internal static string? FgTypeAdvisoryKey(string? fgType, IReadOnlyList<GpuAdapter>? adapters = null)
    {
        var list = adapters ?? Detect();
        if (list.Count == 0 || string.IsNullOrEmpty(fgType))
            return null;
        if (string.Equals(fgType, "dlss", StringComparison.OrdinalIgnoreCase) && !HasVendor("Nvidia", list))
            return "launchParamsFgDlssNonNvidiaHint";
        if (string.Equals(fgType, "fsr4", StringComparison.OrdinalIgnoreCase) && !HasArchitecture("RDNA 4", list))
            return "launchParamsFgFsr4Hint";
        return null;
    }
}
