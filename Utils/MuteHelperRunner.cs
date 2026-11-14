using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace TwitchBetBot.Utils
{
    /// <summary>
    /// Глушение звука игры через крошечный помощник, скомпилированный под .NET Framework 4.8
    /// встроенным в Windows компилятором (csc.exe) и запускаемый отдельным процессом.
    ///
    /// Зачем так: классический COM-интероп (RCW) стабильно работает на .NET Framework
    /// десятки лет, а встроенный маршалинг .NET 10 в некоторых окружениях падает
    /// AccessViolation - поэтому вся COM-работа вынесена и в отдельный процесс, и на net48.
    /// Упал помощник - бот продолжает работать и пишет ошибку в лог.
    /// </summary>
    public static class MuteHelperRunner
    {
        private static readonly object _lock = new object();
        private static string _helperExePath;

        private const int ExitOk = 0;
        private const int ExitArgs = 2;
        private const int ExitProcessNotFound = 3;
        private const int ExitNoSession = 4;
        private const int ExitError = 5;

        // Исходник помощника. Синтаксис ограничен C# 5 - компилятор из Framework v4.0.30319 новее не понимает.
        private const string HelperSource = @"
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

static class MuteProgram
{
    [ComImport, Guid(""BCDE0395-E52F-467C-8E3D-C4579291692E"")]
    class MMDeviceEnumeratorComObject { }

    [ComImport, Guid(""0BD7A1BE-7A1A-44DB-8397-CC5392387B5E""), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        int GetCount(out int deviceCount);
        int Item(int index, out IMMDevice device);
    }

    [ComImport, Guid(""A95664D2-9614-4F35-A746-DE8DB63617E6""), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
    }

    [ComImport, Guid(""D666063F-1587-4E43-81F1-B948E807363F""), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid(""77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F""), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionManager2
    {
        int GetAudioSessionControl(IntPtr audioSessionGuid, int streamFlags, out IntPtr sessionControl);
        int GetSimpleAudioVolume(IntPtr audioSessionGuid, int streamFlags, out IntPtr audioVolume);
        int GetSessionEnumerator(out IAudioSessionEnumerator sessionEnumerator);
    }

    [ComImport, Guid(""E2F5BB11-0570-40CA-ACDD-3AA01277DEE8""), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionEnumerator
    {
        int GetCount(out int sessionCount);
        int GetSession(int index, out IAudioSessionControl2 session);
    }

    [ComImport, Guid(""F4B1A599-7266-4319-A8CA-E70ACB11E8CD""), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioSessionControl2
    {
        int GetState(out int state);
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string displayName);
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string displayName, ref Guid eventContext);
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string iconPath);
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string iconPath, ref Guid eventContext);
        int GetProcessId(out uint processId);
        int IsSystemSoundsSession();
        int SetDuckingPreference(bool optOut);
    }

    [ComImport, Guid(""87CE5498-68D6-44E5-9215-6DA47EF883D8""), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISimpleAudioVolume
    {
        int SetMasterVolume(float level, ref Guid eventContext);
        int GetMasterVolume(out float level);
        int SetMute(bool mute, ref Guid eventContext);
        int GetMute(out bool mute);
    }

    [ComImport, Guid(""5CDF2C82-841E-4546-9722-0CF74078229A""), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr notify);
        int UnregisterControlChangeNotify(IntPtr notify);
        int GetChannelCount(out uint channels);
        int SetMasterVolumeLevel(float levelDb, ref Guid ctx);
        int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        int GetMasterVolumeLevel(out float levelDb);
        int GetMasterVolumeLevelScalar(out float level);
        int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid ctx);
        int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid ctx);
        int GetChannelVolumeLevel(uint channel, out float levelDb);
        int GetChannelVolumeLevelScalar(uint channel, out float level);
        int SetMute(bool mute, ref Guid ctx);
        int GetMute(out bool mute);
    }

    static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == ""endpoint"")
        {
            return EndpointMode(args[1] == ""1"");
        }

        if (args.Length < 2) return 2;
        bool mute = args[1] == ""1"";
        return SessionMode(args[0], mute);
    }

    // Мьют всего устройства вывода (fallback, если пер-сессионный путь невозможен)
    static int EndpointMode(bool mute)
    {
        try
        {
            var devEnum = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            IMMDeviceCollection devices;
            devEnum.EnumAudioEndpoints(0, 1, out devices);

            int deviceCount;
            devices.GetCount(out deviceCount);

            bool changed = false;
            var g = Guid.Empty;
            for (int d = 0; d < deviceCount; d++)
            {
                IMMDevice device;
                try
                {
                    if (devices.Item(d, out device) != 0 || device == null) continue;
                }
                catch { continue; }

                object o;
                var iidVolume = new Guid(""5CDF2C82-841E-4546-9722-0CF74078229A"");
                try
                {
                    if (device.Activate(ref iidVolume, 0x17, IntPtr.Zero, out o) != 0 || o == null) continue;
                }
                catch { continue; }

                var volume = (IAudioEndpointVolume)o;
                try
                {
                    volume.SetMute(mute, ref g);
                    changed = true;
                }
                catch { }
            }

            ExitHard(changed ? 0u : 4u);
            return changed ? 0 : 4;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            ExitHard(5);
            return 5;
        }
    }

    // Мьют конкретного процесса по сессиям (хирургический вариант)
    static int SessionMode(string processName, bool mute)
    {
        var pids = new HashSet<uint>();
        foreach (Process p in Process.GetProcessesByName(processName))
            pids.Add((uint)p.Id);
        if (pids.Count == 0)
        {
            Console.Error.WriteLine(""process "" + processName + "".exe not found"");
            return 3;
        }

        // ВАЖНО: на некоторых системах аудиософт с хуками (Nahimic, Sonic Studio и т.п.)
        // крашит COM-объекты аудиосессий при Release. Поэтому объекты мы не освобождаем
        // вовсе и выходим через TerminateProcess: ОС сама заберёт память мгновенно,
        // финализаторы не вызовутся, краш невозможен.
        try
        {
            // Обходим ВСЕ активные устройства вывода: Dota 2 может играть не в устройство
            // по умолчанию (наушники/виртуальный кабель/OB-микшер), а сессии живут
            // на своём устройстве.
            var devEnum = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            IMMDeviceCollection devices;
            devEnum.EnumAudioEndpoints(0 /*eRender*/, 1 /*DEVICE_STATE_ACTIVE*/, out devices);

            int deviceCount;
            devices.GetCount(out deviceCount);

            bool changed = false;
            var seenPids = new List<uint>();

            for (int d = 0; d < deviceCount; d++)
            {
                IMMDevice device;
                try
                {
                    if (devices.Item(d, out device) != 0 || device == null) continue;
                }
                catch { continue; }

                object mgrObj;
                var iidManager = new Guid(""77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"");
                try
                {
                    if (device.Activate(ref iidManager, 0x17, IntPtr.Zero, out mgrObj) != 0 || mgrObj == null) continue;
                }
                catch { continue; }

                var mgr = (IAudioSessionManager2)mgrObj;

                IAudioSessionEnumerator sessions;
                try
                {
                    mgr.GetSessionEnumerator(out sessions);
                }
                catch { continue; }

                int count;
                try
                {
                    sessions.GetCount(out count);
                }
                catch { continue; }

                for (int i = 0; i < count; i++)
                {
                    IAudioSessionControl2 ctl;
                    try
                    {
                        if (sessions.GetSession(i, out ctl) != 0 || ctl == null) continue;
                    }
                    catch { continue; }

                    try
                    {
                        uint pid;
                        ctl.GetProcessId(out pid);
                        if (pid != 0) seenPids.Add(pid);
                        if (pid == 0 || !pids.Contains(pid)) continue;

                        var volume = ctl as ISimpleAudioVolume;
                        if (volume == null) continue;

                        var emptyGuid = Guid.Empty;
                        volume.SetMute(mute, ref emptyGuid);
                        changed = true;
                    }
                    catch { }
                }
            }

            if (!changed)
            {
                Console.Error.WriteLine(""sessions pids: "" + string.Join("","", seenPids));
                ExitHard(4u);
            }

            ExitHard(0u);
            return 0; // сюда не дойдёт - на всякий случай
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            ExitHard(5);
            return 5;
        }
    }

    [DllImport(""kernel32.dll"")]
    static extern bool TerminateProcess(IntPtr hProcess, uint exitCode);

    [DllImport(""kernel32.dll"")]
    static extern IntPtr GetCurrentProcess();

    static void ExitHard(uint code)
    {
        Thread.Sleep(150); // даём stderr уйти в pipe до мгновенного завершения
        TerminateProcess(GetCurrentProcess(), code);
    }
}
";

        /// <summary>
        /// Глушит/возвращает звук процессу через net48-помощника.
        /// </summary>
        public static bool TrySetProcessMute(string processName, bool mute, out string error)
        {
            lock (_lock)
            {
                error = null;
                try
                {
                    string helperExe = EnsureHelperCompiled(out error);
                    if (helperExe == null)
                        return false;

                    using var helper = new Process();
                    helper.StartInfo = new ProcessStartInfo
                    {
                        FileName = helperExe,
                        Arguments = $"\"{processName}\" {(mute ? 1 : 0)}",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardError = true,
                        RedirectStandardOutput = true,
                        StandardErrorEncoding = Encoding.UTF8
                    };

                    if (!helper.Start())
                    {
                        error = "не удалось запустить помощник мьюта";
                        return false;
                    }

                    string helperError = helper.StandardError.ReadToEnd();
                    if (!helper.WaitForExit(8000))
                    {
                        try { helper.Kill(); } catch { }
                        error = "таймаут помощника мьюта";
                        return false;
                    }

                    switch (helper.ExitCode)
                    {
                        case ExitOk:
                            return true;
                        case ExitArgs:
                            error = "помощник запущен с неверными аргументами";
                            return false;
                        case ExitProcessNotFound:
                            error = $"процесс {processName}.exe не найден";
                            return false;
                        case ExitNoSession:
                            error = "у игры нет активной аудиосессии на известных устройствах (проверь, что Dota 2 выводит звук)";
                            if (!string.IsNullOrWhiteSpace(helperError))
                                error += "; " + helperError.Trim();
                            return false;
                        default:
                            error = string.IsNullOrWhiteSpace(helperError)
                                ? $"помощник завершился с кодом {helper.ExitCode}"
                                : helperError.Trim();
                            return false;
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }
        }

        private static string EnsureHelperCompiled(out string error)
        {
            error = null;

            if (_helperExePath != null && File.Exists(_helperExePath))
                return _helperExePath;

            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TwitchBetBot");
            string exePath = Path.Combine(dir, "FakePickMuteHelper.exe");
            string srcPath = Path.Combine(dir, "FakePickMuteHelper.cs");

            if (File.Exists(exePath))
            {
                _helperExePath = exePath;
                return exePath;
            }

            string csc = FindCscCompiler();
            if (csc == null)
            {
                error = "не найден компилятор .NET Framework (csc.exe)";
                return null;
            }

            Directory.CreateDirectory(dir);
            File.WriteAllText(srcPath, HelperSource, new UTF8Encoding(false));

            using var compiler = new Process();
            compiler.StartInfo = new ProcessStartInfo
            {
                FileName = csc,
                Arguments = $"/nologo /target:exe /platform:anycpu /preferreduilang:en /out:\"{exePath}\" \"{srcPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            compiler.Start();
            string compilerOutput = compiler.StandardError.ReadToEnd() + compiler.StandardOutput.ReadToEnd();
            compiler.WaitForExit(20000);

            if (compiler.ExitCode != 0 || !File.Exists(exePath))
            {
                error = "ошибка компиляции помощника: " + compilerOutput.Trim();
                return null;
            }

            _helperExePath = exePath;
            return exePath;
        }

        private static string FindCscCompiler()
        {
            string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string[] candidates =
            {
                Path.Combine(windir, "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe"),
                Path.Combine(windir, "Microsoft.NET", "Framework", "v4.0.30319", "csc.exe")
            };

            foreach (var path in candidates)
            {
                if (File.Exists(path))
                    return path;
            }

            return null;
        }

        /// <summary>
        /// Глушит/возвращает звук ВСЕХ устройств вывода (fallback, когда пер-сессионный
        /// мьют невозможен из-за аудиософта, перехватывающего сессии).
        /// </summary>
        public static bool TrySetEndpointsMute(bool mute, out string error)
        {
            lock (_lock)
            {
                error = null;
                try
                {
                    string helperExe = EnsureHelperCompiled(out error);
                    if (helperExe == null)
                        return false;

                    using var helper = new Process();
                    helper.StartInfo = new ProcessStartInfo
                    {
                        FileName = helperExe,
                        Arguments = $"endpoint {(mute ? 1 : 0)}",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardError = true,
                        RedirectStandardOutput = true,
                        StandardErrorEncoding = Encoding.UTF8
                    };

                    if (!helper.Start())
                    {
                        error = "не удалось запустить помощник мьюта";
                        return false;
                    }

                    string helperError = helper.StandardError.ReadToEnd();
                    if (!helper.WaitForExit(8000))
                    {
                        try { helper.Kill(); } catch { }
                        error = "таймаут помощника мьюта";
                        return false;
                    }

                    if (helper.ExitCode == ExitOk)
                        return true;

                    error = string.IsNullOrWhiteSpace(helperError)
                        ? $"помощник завершился с кодом {helper.ExitCode}"
                        : helperError.Trim();
                    return false;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }
        }
    }
}
