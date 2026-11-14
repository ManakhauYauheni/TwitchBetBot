using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace TwitchBetBot.Utils
{
    /// <summary>
    /// Громкость Dota 2 через ползунок в классическом микшере Windows (SndVol).
    ///
    /// Зачем: на некоторых системах перечисление аудиосессий WASAPI сломано
    /// (несуществующие PID, битые объекты), но микшер видит приложение по имени.
    /// Здесь используется только user32: находим окно SndVol, в нём тайл "Dota 2"
    /// (Static с текстом "Dota 2") и его трекбар (msctls_trackbar32).
    /// Позиция меняется сообщением TBM_SETPOSNOTIFY - оно двигает ползунок
    /// и уведомляет окно-владельца, как при движении мышью, поэтому громкость
    /// применяется по-настоящему.
    /// </summary>
    public static class MixerVolumeController
    {
        private const int WM_USER = 0x0400;
        private const int TBM_GETPOS = WM_USER;          // 0x0400
        private const int TBM_GETRANGEMAX = WM_USER + 2; // 0x0402
        private const int TBM_SETPOSNOTIFY = WM_USER + 34; // 0x0422 - с уведомлением владельца

        private const int GA_PARENT = 2;

        private static IntPtr _cachedTrackbar;
        private static readonly object _lock = new object();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc proc, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int maxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, int flags);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hwnd);

        private delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

        /// <summary>
        /// Глушит Dota 2 через микшер. Возвращает исходную громкость (0-100) для восстановления.
        /// </summary>
        public static bool TryMuteDota(out int originalVolume, out string error)
        {
            lock (_lock)
            {
                originalVolume = -1;
                error = null;
                try
                {
                    IntPtr trackbar = FindDotaTrackbar(out error);
                    if (trackbar == IntPtr.Zero)
                        return false;

                    int max = SendMessage(trackbar, TBM_GETRANGEMAX, IntPtr.Zero, IntPtr.Zero).ToInt32();

                    if (max <= 0)
                    {
                        error = "у ползунка Dota 2 в микшере странный диапазон";
                        return false;
                    }

                    // Первое чтение позиции может вернуть 0, пока контрол не прогрет -
                    // перечитываем несколько раз и берём максимум.
                    int original = 0;
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        int p = SendMessage(trackbar, TBM_GETPOS, IntPtr.Zero, IntPtr.Zero).ToInt32();
                        if (p > original)
                            original = p;
                        if (original > 0)
                            break;
                        System.Threading.Thread.Sleep(200);
                    }

                    // Если прочитать не удалось вовсе - считаем, что у доты была
                    // громкость 80 (типичное значение), и восстановим её.
                    if (original <= 0)
                        original = 80;

                    originalVolume = original;

                    SendMessage(trackbar, TBM_SETPOSNOTIFY, IntPtr.Zero, IntPtr.Zero);
                    int after = SendMessage(trackbar, TBM_GETPOS, IntPtr.Zero, IntPtr.Zero).ToInt32();
                    if (after != 0)
                    {
                        error = $"ползунок не встал в 0 (осталось {after})";
                        return false;
                    }

                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }
        }

        /// <summary>Возвращает громкость Dota 2 в микшере на заданное значение.</summary>
        public static bool TryRestoreDota(int volume, out string error)
        {
            lock (_lock)
            {
                error = null;
                try
                {
                    IntPtr trackbar = FindDotaTrackbar(out error);
                    if (trackbar == IntPtr.Zero)
                        return false;

                    if (volume < 0)
                        volume = 0;
                    if (volume > 100)
                        volume = 100;

                    SendMessage(trackbar, TBM_SETPOSNOTIFY, IntPtr.Zero, (IntPtr)volume);
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
            }
        }

        /// <summary>Текущая громкость Dota 2 в микшере (-1, если не найдена).</summary>
        public static int GetDotaVolume()
        {
            lock (_lock)
            {
                try
                {
                    IntPtr trackbar = FindDotaTrackbar(out _);
                    if (trackbar == IntPtr.Zero)
                        return -1;
                    return SendMessage(trackbar, TBM_GETPOS, IntPtr.Zero, IntPtr.Zero).ToInt32();
                }
                catch
                {
                    return -1;
                }
            }
        }

        private static IntPtr FindDotaTrackbar(out string error)
        {
            error = null;

            if (_cachedTrackbar != IntPtr.Zero && IsWindow(_cachedTrackbar))
            {
                // тайл Dota 2 мог пропасть (игра закрыта) - проверяем, что это всё ещё трекбар
                var cls = new StringBuilder(64);
                GetClassName(_cachedTrackbar, cls, 64);
                if (cls.ToString() == "msctls_trackbar32")
                    return _cachedTrackbar;
                _cachedTrackbar = IntPtr.Zero;
            }

            IntPtr mixer = FindMixerWindow();
            if (mixer == IntPtr.Zero)
            {
                error = "не найдено окно микшера (SndVol)";
                return IntPtr.Zero;
            }

            // Ищем Static с текстом "Dota 2", затем трекбар в его родительском тайле
            var statics = new List<IntPtr>();
            CollectChildren(mixer, "Static", statics, 0);

            foreach (var stat in statics)
            {
                var text = new StringBuilder(128);
                GetWindowText(stat, text, 128);
                if (!text.ToString().Contains("Dota"))
                    continue;

                IntPtr tile = GetAncestor(stat, GA_PARENT);
                if (tile == IntPtr.Zero)
                    continue;

                var trackbars = new List<IntPtr>();
                CollectChildren(tile, "msctls_trackbar32", trackbars, 2);
                if (trackbars.Count > 0)
                {
                    _cachedTrackbar = trackbars[0];
                    return _cachedTrackbar;
                }
            }

            error = "ползунок Dota 2 не найден в микшере (игра запущена и играет звук?)";
            return IntPtr.Zero;
        }

        private static IntPtr FindMixerWindow()
        {
            // Главное окно процесса SndVol; если микшер закрыт - запускаем.
            // ВАЖНО: свёрнутый sndvol не применяет изменения ползунка - окно
            // разворачивается (без кражи фокуса) и убирается за экран, чтобы
            // не попасть в стрим и не мешать.
            IntPtr hwnd = IntPtr.Zero;
            var processes = Process.GetProcessesByName("SndVol");
            if (processes.Length > 0 && processes[0].MainWindowHandle != IntPtr.Zero)
            {
                hwnd = processes[0].MainWindowHandle;
            }
            else
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = Environment.SystemDirectory + "\\SndVol.exe",
                        UseShellExecute = true
                    });
                }
                catch
                {
                    return IntPtr.Zero;
                }

                for (int i = 0; i < 20; i++)
                {
                    System.Threading.Thread.Sleep(150);
                    processes = Process.GetProcessesByName("SndVol");
                    if (processes.Length > 0 && processes[0].MainWindowHandle != IntPtr.Zero)
                    {
                        hwnd = processes[0].MainWindowHandle;
                        break;
                    }
                }

                if (hwnd == IntPtr.Zero)
                    return IntPtr.Zero;
            }

            EnsureWindowUsable(hwnd);
            return hwnd;
        }

        private const int SW_SHOWNOACTIVATE = 4;
        private const int SWP_NOSIZE = 0x1;
        private const int SWP_NOZORDER = 0x4;
        private const int SWP_NOACTIVATE = 0x10;

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int cmd);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        private static void EnsureWindowUsable(IntPtr hwnd)
        {
            // Разворачиваем без активации (фокус остаётся в доте) и прячем за экран
            ShowWindow(hwnd, SW_SHOWNOACTIVATE);
            SetWindowPos(hwnd, IntPtr.Zero, -32000, -32000, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
        }

        private static void CollectChildren(IntPtr parent, string className, List<IntPtr> result, int depth)
        {
            if (depth > 6)
                return;

            EnumChildWindows(parent, (h, l) =>
            {
                var cls = new StringBuilder(64);
                GetClassName(h, cls, 64);
                if (cls.ToString() == className)
                    result.Add(h);

                CollectChildren(h, className, result, depth + 1);
                return true;
            }, IntPtr.Zero);
        }
    }
}
