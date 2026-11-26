using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace Unfunny.HarmonyPatches
{
    internal static class SeasonalDateOverrides
    {
        private const BindingFlags DeclaredMembers = BindingFlags.Public | BindingFlags.NonPublic |
            BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        private static readonly object Gate = new();
        private static readonly HashSet<MethodBase> PatchedMethods = new();
        private static readonly Dictionary<FieldInfo, bool> CachedFlags = new();
        private static readonly MethodInfo NowGetter = typeof(DateTime).GetProperty(nameof(DateTime.Now)).GetGetMethod();
        private static readonly MethodInfo UtcNowGetter = typeof(DateTime).GetProperty(nameof(DateTime.UtcNow)).GetGetMethod();
        private static readonly MethodInfo SeasonalNow = typeof(SeasonalDateOverrides).GetMethod(nameof(GetSeasonalNow), DeclaredMembers);
        private static readonly MethodInfo SeasonalUtcNow = typeof(SeasonalDateOverrides).GetMethod(nameof(GetSeasonalUtcNow), DeclaredMembers);
        private static readonly HarmonyMethod TranspilerMethod = new(typeof(SeasonalDateOverrides), nameof(Transpiler));
        private static readonly Target[] Targets =
        {
            new("JDFixer", "JDFixer.TimeSetup", "Inject"),
            new("JDFixer", "JDFixer.TimeController", "CreateText"),
            new("Counters+", "CountersPlus.ConfigModels.MainConfigModel", "get_IsAprilFools"),
            new("Counters+", "CountersPlus.UI.ViewControllers.CountersPlusCreditsViewController", "DidActivate"),
            new("MenuSaberColors", "MenuSaberColors.Plugin", "get_IsAprilFools"),
            new("BeatSaviorUI", "BeatSaviorUI.Plugin", ".ctor"),
            new("SongCore", "SongCore.UI.ProgressBar", "Awake"),
            new("CustomSabersLite", "CustomSabersLite.Installers.CustomSabersMenuInstaller", "InstallBindings",
                "CustomSabersLite.Installers.MenuInstaller"),
            new("Shaffuru", "Shaffuru.GameLogic.IntroPlayer", "Initialize"),
            new("Shaffuru", "Shaffuru.MenuLogic.Anlasser", "UpdateFakeBeatmap")
        };
        private static volatile bool _enabled;

        internal static void Enable()
        {
            lock (Gate)
            {
                if (_enabled) return;
                _enabled = true;
                AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                    PatchAssembly(assembly);
            }
        }

        internal static void Disable()
        {
            lock (Gate)
            {
                if (!_enabled) return;
                _enabled = false;
                AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
                try
                {
                    Plugin.HarmonyInstance.UnpatchSelf();
                }
                finally
                {
                    PatchedMethods.Clear();
                    foreach (var flag in CachedFlags)
                    {
                        try
                        {
                            if (!(bool)flag.Key.GetValue(null)) flag.Key.SetValue(null, flag.Value);
                        }
                        catch (Exception ex)
                        {
                            Plugin.Log.Warn($"Could not restore seasonal flag {flag.Key.DeclaringType?.FullName}: {ex}");
                        }
                    }
                    CachedFlags.Clear();
                }
            }
        }

        private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args)
        {
            lock (Gate)
            {
                if (_enabled) PatchAssembly(args.LoadedAssembly);
            }
        }

        private static void PatchAssembly(Assembly assembly)
        {
            string assemblyName;
            try
            {
                assemblyName = assembly.GetName().Name;
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"Could not inspect an assembly for seasonal checks: {ex}");
                return;
            }
            foreach (var target in Targets)
            {
                if (target.AssemblyName != assemblyName) continue;
                MethodBase method = null;
                try
                {
                    var type = assembly.GetType(target.TypeName, false);
                    if (type == null && target.FallbackTypeName != null)
                        type = assembly.GetType(target.FallbackTypeName, false);
                    if (type != null)
                    {
                        if (target.MethodName == ".ctor")
                        {
                            var constructors = type.GetConstructors(DeclaredMembers & ~BindingFlags.Static);
                            if (constructors.Length == 1) method = constructors[0];
                        }
                        else
                        {
                            method = type.GetMethod(target.MethodName, DeclaredMembers);
                        }
                    }
                    if (method == null)
                    {
                        Plugin.Log.Warn($"Seasonal check not found: {target.TypeName}.{target.MethodName}");
                        continue;
                    }
                    if (!PatchedMethods.Add(method)) continue;
                    Plugin.HarmonyInstance.Patch(method, transpiler: TranspilerMethod);
                }
                catch (Exception ex)
                {
                    if (method != null) PatchedMethods.Remove(method);
                    Plugin.Log.Warn($"Could not narrow seasonal check {target.TypeName}.{target.MethodName}: {ex}");
                }
            }

            if (assemblyName == "Tweaks55") SuppressCachedAprilFlag(assembly);
        }

        private static void SuppressCachedAprilFlag(Assembly assembly)
        {
            try
            {
                var now = DateTime.Now;
                if (now.Month != 4 || now.Day != 1) return;
                var flag = assembly.GetType("Tweaks55.UI.MAN", false)?.GetField("isAprilFirst", DeclaredMembers);
                if (flag == null || !flag.IsStatic || flag.IsInitOnly || flag.FieldType != typeof(bool)) return;
                if (CachedFlags.ContainsKey(flag)) return;

                // This BSML-only flag is cached by a type initializer, which can run before Harmony patches it.
                var original = (bool)flag.GetValue(null);
                CachedFlags.Add(flag, original);
                flag.SetValue(null, false);
            }
            catch (Exception ex)
            {
                Plugin.Log.Warn($"Could not suppress the cached Tweaks55 seasonal flag: {ex}");
            }
        }

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(NowGetter)) instruction.operand = SeasonalNow;
                else if (instruction.Calls(UtcNowGetter)) instruction.operand = SeasonalUtcNow;
                yield return instruction;
            }
        }

        private static DateTime GetSeasonalNow() => AdjustSeasonalDate(DateTime.Now);

        private static DateTime GetSeasonalUtcNow() => AdjustSeasonalDate(DateTime.UtcNow);

        private static DateTime AdjustSeasonalDate(DateTime result)
        {
            if (!_enabled) return result;
            var month = result.Month;
            var day = result.Day;
            if ((month == 4 && day == 1) || (month == 4 && day == 22) || (month == 12 && day == 18))
                return result.AddDays(1);
            return result;
        }

        private sealed class Target
        {
            internal readonly string AssemblyName;
            internal readonly string TypeName;
            internal readonly string MethodName;
            internal readonly string FallbackTypeName;

            internal Target(string assemblyName, string typeName, string methodName, string fallbackTypeName = null)
            {
                AssemblyName = assemblyName;
                TypeName = typeName;
                MethodName = methodName;
                FallbackTypeName = fallbackTypeName;
            }
        }
    }
}
