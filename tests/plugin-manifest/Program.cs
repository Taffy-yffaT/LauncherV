using System.Text.Json;
using LauncherVI.Plugins;

namespace LauncherVI.PluginManifestChecks;

/// <summary>
/// 插件清单与契约门禁的回归检查。
///
/// 只覆盖纯逻辑：清单能不能加载、为什么不能。真正"坏插件不影响启动"的执行路径在
/// LauncherPluginHost（依赖 WinUI，无法在控制台里跑），但那条路径的每个拒绝点都先经过
/// 这里的判定 —— 判定错了，启动器就会去加载一个本该被拒的插件。
/// </summary>
internal static class Program
{
    private static int _pass;
    private static int _fail;

    private static void Check(string name, bool condition, string? detail = null)
    {
        if (condition)
        {
            _pass++;
            Console.WriteLine($"PASS  {name}");
            return;
        }
        _fail++;
        Console.WriteLine($"FAIL  {name}{(detail is null ? "" : $"  ({detail})")}");
    }

    private static int Main()
    {
        GoodManifestLoads();
        MissingFieldsAreRejected();
        FutureContractIsRejected();
        JsonRoundTrip();
        MalformedJsonDoesNotThrow();

        Console.WriteLine();
        Console.WriteLine(_fail == 0 ? $"ALL PASS  ({_pass})" : $"FAILED: {_fail} / {_pass + _fail}");
        return _fail == 0 ? 0 : 1;
    }

    private static void GoodManifestLoads()
    {
        var manifest = new PluginManifest
        {
            Id = "com.example.clock",
            Name = "Clock",
            EntryAssembly = "Example.dll",
            EntryType = "Example.ClockPlugin",
        };
        Check("完整清单可加载", manifest.IsLoadable(out string reason), reason);
        Check("完整清单无拒绝原因", reason.Length == 0, reason);
    }

    private static void MissingFieldsAreRejected()
    {
        var noId = new PluginManifest { EntryAssembly = "a.dll", EntryType = "A.B" };
        Check("缺少 id 被拒", !noId.IsLoadable(out string r1), r1);
        Check("缺 id 的原因可读", r1.Length > 0, r1);

        var noAssembly = new PluginManifest { Id = "com.example.a", EntryType = "A.B" };
        Check("缺少入口程序集被拒", !noAssembly.IsLoadable(out string r2), r2);

        var noType = new PluginManifest { Id = "com.example.a", EntryAssembly = "a.dll" };
        Check("缺少入口类型被拒", !noType.IsLoadable(out string r3), r3);

        var blank = new PluginManifest { Id = "   ", EntryAssembly = "a.dll", EntryType = "A.B" };
        Check("空白 id 被拒", !blank.IsLoadable(out string r4), r4);
    }

    private static void FutureContractIsRejected()
    {
        var future = new PluginManifest
        {
            Id = "com.example.future",
            EntryAssembly = "f.dll",
            EntryType = "F.Plugin",
            ContractVersion = PluginContract.Version + 1,
        };
        Check("更高契约版本被拒", !future.IsLoadable(out string reason), reason);

        var current = new PluginManifest
        {
            Id = "com.example.current",
            EntryAssembly = "c.dll",
            EntryType = "C.Plugin",
            ContractVersion = PluginContract.Version,
        };
        Check("当前契约版本可加载", current.IsLoadable(out string ok), ok);

        var older = new PluginManifest
        {
            Id = "com.example.older",
            EntryAssembly = "o.dll",
            EntryType = "O.Plugin",
            ContractVersion = 0,
        };
        Check("更低契约版本可加载（向后兼容）", older.IsLoadable(out string ok2), ok2);
    }

    private static void JsonRoundTrip()
    {
        const string json = """
        {
          "id": "com.test.roundtrip",
          "name": "往返",
          "version": "2.1.0",
          "author": "someone",
          "description": "desc",
          "contractVersion": 1,
          "entryAssembly": "Rt.dll",
          "entryType": "Rt.Plugin"
        }
        """;

        PluginManifest? manifest = null;
        try
        {
            manifest = JsonSerializer.Deserialize<PluginManifest>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException error)
        {
            Check("合法 plugin.json 可解析", false, error.Message);
            return;
        }

        Check("合法 plugin.json 可解析", manifest is not null);
        Check("id 正确", manifest?.Id == "com.test.roundtrip", manifest?.Id);
        Check("entryAssembly 正确", manifest?.EntryAssembly == "Rt.dll", manifest?.EntryAssembly);
        if (manifest is null)
        {
            Check("可加载", false, "manifest 为 null");
            return;
        }
        Check("可加载", manifest.IsLoadable(out string reason), reason);
    }

    private static void MalformedJsonDoesNotThrow()
    {
        const string broken = "{ this is not json";
        bool threw = false;
        try
        {
            JsonSerializer.Deserialize<PluginManifest>(broken,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            threw = true;
        }
        // 解析失败本身是会抛的；宿主在调用点捕获并跳过该插件。这里只确认异常类型可预期，
        // 不会变成 StackOverflow / OutOfMemory 这类抓不住的东西。
        Check("坏 JSON 抛的是 JsonException", threw);

        var empty = new PluginManifest();
        bool emptyLoadable = empty.IsLoadable(out string emptyReason);
        Check("空清单被拒（不会尝试加载）", !emptyLoadable, emptyReason);
    }
}
