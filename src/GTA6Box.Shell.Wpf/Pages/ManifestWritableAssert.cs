using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace GTA6Box.Shell.Wpf.Pages;

/// <summary>
/// [OPT] G5 第二轮 P1：`options.ini` 这类**游戏自己会改**的配置不该参与大小校验。
/// 清单记的是打包时大小，游戏跑一次就变，那个"不一致"永远存在——用户只会以为文件坏了、
/// 反复点修复却永远修不掉。反过来，核心文件（larp.exe / xinput1_4.dll / mods 里的 asi、dll）
/// 大小不符**必须仍然报**，不许一刀切放开。
/// </summary>
internal static class ManifestWritableAssert
{
    public static int Run(List<string> log)
    {
        int fails = 0;
        var tmp = Path.Combine(Path.GetTempPath(), "gta6box-manifest-writable");
        try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
        Directory.CreateDirectory(Path.Combine(tmp, "bin"));

        // 清单：可写配置差 2B（应当忽略）+ 核心文件差很多（必须报）
        var manifest = new
        {
            files = new object[]
            {
                new { path = "options.ini", size = 93 },
                new { path = "bin/xinput1_4.dll", size = 999999 },
            }
        };
        File.WriteAllText(Path.Combine(tmp, ".manifest.json"), JsonSerializer.Serialize(manifest));
        File.WriteAllText(Path.Combine(tmp, "options.ini"), new string('x', 95));   // 实际 95B ≠ 清单 93B
        var proxy = Path.Combine(tmp, "bin", "xinput1_4.dll");
        File.WriteAllBytes(proxy, new byte[173056]);

        var r = ManifestCheck.Run(tmp);
        bool writableIgnored = !r.SizeBad.Any(s => s.Contains("options.ini"));
        bool coreStillCaught = r.SizeBad.Any(s => s.Contains("xinput1_4.dll"));
        log.Add($"[OPT] 可写配置不参与大小校验 -> options.ini 被报={!writableIgnored}（期望 False），"
            + $"核心文件 xinput1_4.dll 仍被报={coreStillCaught}（期望 True） 明细：[{string.Join("；", r.SizeBad)}] "
            + $"{(writableIgnored && coreStillCaught ? "PASS" : "FAIL")}");
        if (!writableIgnored || !coreStillCaught) fails++;

        try { Directory.Delete(tmp, true); } catch { }
        return fails;
    }
}
