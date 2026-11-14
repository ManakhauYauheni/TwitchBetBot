using Dota2GSI;
using Dota2GSI.Nodes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using TwitchBetBot.Models;
using TwitchBetBot.Utils;

namespace TwitchBetBot.Services
{
    /// <summary>
    /// Анти-снайпер: прячет настоящий звук пика героя и подменяет его фейковым.
    ///
    /// Как это работает:
    /// 1. GSI сообщает этап "выбор героев" - бот глушит аудиосессию dota2.exe
    ///    (как регулятор в микшере Windows), и настоящая реплика пика не попадает в стрим.
    /// 2. GSI сообщает, что герой зафиксирован (gs.Hero.LocalPlayer.Name) - бот мгновенно
    ///    играет случайную реплику ДРУГОГО героя из папки Sounds/FakePick.
    /// 3. Когда этап выбора заканчивается - звук игры возвращается.
    ///
    /// Зрители слышат только фейк и делают выводы по неправильному герою.
    /// </summary>
    public class FakePickSoundService
    {
        private const string GameProcessName = "dota2";
        private const string SoundsSubFolder = "Sounds/FakePick";
        private static readonly string[] AudioExtensions = { ".mp3", ".wav", ".wma" };

        // Настоящая реплика пика длится 2-4 сек; глушим с запасом на время реакции бота.
        private static readonly TimeSpan PickMomentMuteDuration = TimeSpan.FromSeconds(5);

        // Защита от "вечной" глушёнки, если GSI умер на этапе выбора.
        private static readonly TimeSpan MaxMuteDuration = TimeSpan.FromMinutes(8);
        private static readonly TimeSpan NoDataUnmuteDelay = TimeSpan.FromSeconds(60);

        private static readonly TimeSpan MuteRetryInterval = TimeSpan.FromSeconds(30);

        // Минимальный интервал между попытками запуска помощника
        private static readonly TimeSpan MuteAttemptInterval = TimeSpan.FromSeconds(2);

        // Endpoint-режим: сколько глушить ревил пиков (переход из выбора героев в
        // стратегию) - в этот момент звучат настоящие пик-звуки
        private static readonly TimeSpan RevealMuteTail = TimeSpan.FromSeconds(5);

        private DateTime _lastMuteAttempt = DateTime.MinValue;

        // Свой пик уже детектнут и покрыт - во время выбора героев звук можно вернуть
        private bool _pickCovered;
        // Фейк уже ушёл в стрим в этом матче
        private bool _fakePlayed;

        // Отложенное снятие endpoint-мьюта (+_generation против устаревших задач)
        private bool _pendingUnmute;
        private string _pendingFakeNpc = "";
        private int _pendingGeneration;
        private bool _lastStateWasPickPhase;

        private readonly AppConfig _config;
        private readonly Action<string> _log;
        private readonly object _stateLock = new object();
        private readonly object _muteLock = new object();
        private readonly System.Timers.Timer _watchdog;

        private MediaPlayer _player;

        private bool _isMuted;
        private DateTime _mutedAt;
        private bool _muteFromPickMoment;
        private DateTime _lastMuteFailLog = DateTime.MinValue;

        // Режим активного глушения: Session - заглушен только процесс игры,
        // Endpoint - заглушены все устройства вывода (fallback для систем,
        // где аудиосессии сломаны аудиософтом с хуками).
        private const int MuteModeNone = 0;
        private const int MuteModeSession = 1;
        private const int MuteModeEndpoint = 2;
        private const int MuteModeMixer = 3;
        private const int MuteModeObs = 4;
        private readonly ObsMuteController _obs = new ObsMuteController();
        private int _muteMode = MuteModeNone;
        // Каким способом глушили в последний раз (Endpoint - значит на ревиле нужен
        // короткий ре-мьют, session-режим ревил накрывает сам)
        private bool _lastMuteWasEndpoint;
        private string _lastGameState = "";

        // Mixer-режим: исходная громкость доты в микшере (для восстановления)
        private int _mixerOriginalVolume;
        // Mixer-режим: сколько держать доту заглушенной после своего пика
        private static readonly TimeSpan MixerPostPickTail = TimeSpan.FromSeconds(8);

        // Obs-режим: сколько держать тишину после детекта пика (настоящий пик-звук
        // должен полностью уйти в неё), затем возвращаем источники и играем фейк
        private static readonly TimeSpan ObsUnmuteDelay = TimeSpan.FromSeconds(8);

        private string _matchKey = "";
        private string _pickedHeroNpc = "";
        private string _lastFakeNpc = "";
        private bool _noSoundsWarned;

        public string SoundsFolderPath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Sounds", "FakePick");

        public FakePickSoundService(AppConfig config, Action<string> log)
        {
            _config = config;
            _log = log ?? (_ => { });

            _watchdog = new System.Timers.Timer(15000);
            _watchdog.Elapsed += (s, e) => WatchdogCheck();
            _watchdog.Start();

            if (Application.Current != null)
            {
                Application.Current.Exit += (s, e) => Stop();
            }
            AppDomain.CurrentDomain.ProcessExit += (s, e) => Stop();

            // Автоподключение к OBS при старте: кнопка нужна только для настройки
            if (_config.FakePickEnabled && !string.IsNullOrWhiteSpace(_config.ObsHost))
            {
                Task.Run(() =>
                {
                    if (_obs.EnsureConnected(_config.ObsHost, _config.ObsPassword, out string err))
                        _log("FakePick: OBS подключён автоматически");
                    else
                        _log($"FakePick: OBS не подключён (подключусь сам при начале матча): {err}");
                });
            }
        }

        /// <summary>Сколько корректных звуковых файлов лежит в папке бота.</summary>
        public int GetAvailableSoundCount()
        {
            return ScanSoundFiles().Count;
        }

        /// <summary>Список героев, чьи звуки есть в папке (отображаемые названия).</summary>
        public List<string> GetAvailableHeroNames()
        {
            return ScanSoundFiles()
                .Select(f => DotaHeroes.GetDisplayName(f.NpcName))
                .OrderBy(n => n)
                .ToList();
        }

        /// <summary>
        /// Вызывается на каждый GSI-пакет. Быстро, потокобезопасно, без блокировок UI.
        /// </summary>
        public void ProcessGameState(GameState gs)
        {
            if (!_config.FakePickEnabled)
            {
                EnsureUnmuted();
                return;
            }

            try
            {
                if (gs?.Map == null || gs.IsSpectating)
                    return;

                var gameState = gs.Map.GameState.ToString();
                _lastGameState = gameState;
                bool pickPhase = gameState.Contains("HERO_SELECTION");
                bool strategyTime = gameState.Contains("STRATEGY_TIME");
                bool preGame = gameState.Contains("PRE_GAME");
                bool inPickWindow = pickPhase || strategyTime || preGame;
                bool inMatch = gs.Map.MatchID != 0;

                string matchKey = gs.Map.MatchID.ToString();
                lock (_stateLock)
                {
                    if (matchKey != _matchKey)
                    {
                        // новый матч - сбрасываем зафиксированный пик и планировщики
                        _matchKey = matchKey;
                        _pickedHeroNpc = "";
                        _noSoundsWarned = false;
                        _pickCovered = false;
                        _fakePlayed = false;
                        _lastMuteWasEndpoint = false;
                        _lastStateWasPickPhase = false;
                        CancelPendingUnmute();
                    }
                }

                // Endpoint-режим: выбор героев закончился -> это ревил пиков, там звучат
                // настоящие пик-звуки. Глушим на RevealMuteTail; если фейк ещё не уходил
                // (пик определён только на стратегии) - после тишины уйдёт фейк.
                if (_lastMuteWasEndpoint && _lastStateWasPickPhase && !pickPhase)
                {
                    if (!_isMuted)
                    {
                        MuteGame("ревил пиков");
                    }

                    if (_isMuted && !_pendingUnmute)
                    {
                        _log($"FakePick: держим тишину {RevealMuteTail.TotalSeconds:F0} секунд (ревил пиков){(_fakePlayed ? "" : ", затем фейк")}");
                        ScheduleEndpointUnmute(RevealMuteTail, playFake: !_fakePlayed, heroNpc: _pickedHeroNpc);
                    }
                }
                _lastStateWasPickPhase = pickPhase;

                // Желаемое состояние мьюта:
                // - во время выбора героев глушим, пока свой пик не зафиксирован;
                //   после этого звук возвращаем (через PostPickUnmuteDelay);
                // - INIT / WAIT_FOR_PLAYERS глушим: пик может начаться раньше,
                //   чем GSI рапортует HERO_SELECTION;
                // - session-режим глушит вплоть до начала игры.
                bool wantMuted;
                if (pickPhase)
                    wantMuted = !_pickCovered;
                else if (inMatch && (gameState.Contains("INIT") || gameState.Contains("WAIT_FOR_PLAYERS_TO_LOAD")))
                    wantMuted = true;
                else if (_isMuted && _muteMode == MuteModeSession && inPickWindow)
                    wantMuted = true;
                else
                    wantMuted = false;

                if (_config.MuteGameDuringPickPhase && wantMuted && !_isMuted)
                {
                    MuteGame($"этап выбора ({gameState.Replace("DOTA_GAMERULES_STATE_", "")})");
                }

                // Mixer-режим: возврат громкости строго по расписанию (через N секунд
                // после пика) или по окончании этапа выбора - не мгновенно.
                bool unmuteNow = _isMuted && !_muteFromPickMoment && !wantMuted && !_pendingUnmute
                    && _muteMode != MuteModeMixer && _muteMode != MuteModeObs;
                if (unmuteNow)
                {
                    UnmuteGame("этап выбора закончился");
                }

                // Mixer/Obs-режимы: драфт закончился без нашего пика (дисконнект и т.п.) -
                // возвращаем звук сразу после выхода из окна выбора
                if ((_muteMode == MuteModeMixer || _muteMode == MuteModeObs) && _isMuted && !inPickWindow && !_pendingUnmute)
                {
                    UnmuteGame("этап выбора закончился");
                }

                DetectPick(gs, gameState, pickPhase, strategyTime, preGame);
            }
            catch (Exception ex)
            {
                _log($"FakePick: ошибка обработки состояния: {ex.Message}");
            }
        }

        /// <summary>GSI перестал присылать данные. Если глушим уже давно - снимаем мьют.</summary>
        public void NotifyNoData()
        {
            if (_isMuted && !_muteFromPickMoment && DateTime.Now - _mutedAt > NoDataUnmuteDelay)
            {
                UnmuteGame("нет данных GSI больше минуты");
            }
        }

        /// <summary>Полная остановка: снимаем мьют и глушим плеер.</summary>
        public void Stop()
        {
            try
            {
                CancelPendingUnmute();
                EnsureUnmuted();
                RunOnUi(() =>
                {
                    try
                    {
                        _player?.Stop();
                        _player?.Close();
                    }
                    catch { /* плеер мог быть уже освобождён */ }
                });
            }
            catch { /* приложение закрывается */ }
        }

        /// <summary>Проиграть случайный фейк-звук прямо сейчас (кнопка проверки).</summary>
        /// <summary>
        /// Проверка подключения к OBS: логирует результат и все источники,
        /// чтобы стример скопировал точное имя источника с звуком игры.
        /// </summary>
        public void TestObsConnection()
        {
            if (_obs.Connect(_config.ObsHost, _config.ObsPassword, out string error, out List<string> sources))
            {
                _log($"FakePick: OBS подключён ({_config.ObsHost})");
                if (sources.Count > 0)
                    _log($"FakePick: источники OBS: {string.Join(" | ", sources)}");
                else
                    _log("FakePick: в OBS нет ни одного источника (сцена пуста?)");
                _log("FakePick: впиши в настройки имя источника с звуком игры (например Desktop Audio или Захват приложения dota)");
            }
            else
            {
                _log($"FakePick: OBS не подключён: {error}");
            }
        }

        public void PlayTestSound()
        {
            var candidates = ScanSoundFiles();
            if (candidates.Count == 0)
            {
                _log($"FakePick: в папке \"{SoundsFolderPath}\" нет звуков");
                return;
            }

            var pick = candidates[Random.Shared.Next(candidates.Count)];
            PlayFile(pick);
            _log($"Тест фейк-звука: {DotaHeroes.GetDisplayName(pick.NpcName)}");
        }

        private void DetectPick(GameState gs, string gameState, bool pickPhase, bool strategyTime, bool preGame)
        {
            if (!pickPhase && !strategyTime && !preGame)
                return;

            // 1) Прямой путь: герой локального игрока. В некоторых версиях GSI
            //    заполняется только к концу выбора героев.
            string heroName = gs.Hero?.LocalPlayer?.Name;
            string detectSource = "LocalPlayer";

            // 2) Резерв: смотрим героя в слоте локального игрока - по слотам данные
            //    могут появляться раньше (сразу после лока).
            if (string.IsNullOrEmpty(heroName) || heroName.Contains("none", StringComparison.OrdinalIgnoreCase))
            {
                var local = gs.Player?.LocalPlayer;
                if (local != null && gs.Hero != null)
                {
                    try
                    {
                        var teamHeroes = gs.Hero.GetForTeam(local.Team);
                        if (teamHeroes != null)
                        {
                            foreach (var slotPair in teamHeroes)
                            {
                                if (!Equals(slotPair.Key, local.PlayerSlot))
                                    continue;

                                var details = slotPair.Value as Dota2GSI.Nodes.HeroProvider.HeroDetails;
                                if (details != null && !string.IsNullOrEmpty(details.Name))
                                {
                                    heroName = details.Name;
                                    detectSource = $"слот {local.PlayerSlot}";
                                }
                                break;
                            }
                        }
                    }
                    catch
                    {
                        // нет данных по слоту - используем только LocalPlayer
                    }
                }
            }

            if (string.IsNullOrEmpty(heroName) || heroName.Contains("none", StringComparison.OrdinalIgnoreCase))
                return;

            string heroNpc = NormalizeNpcName(heroName);
            if (string.IsNullOrEmpty(heroNpc))
                return;

            bool isNewPick;
            lock (_stateLock)
            {
                isNewPick = !string.Equals(_pickedHeroNpc, heroNpc, StringComparison.OrdinalIgnoreCase);
                if (isNewPick)
                {
                    _pickedHeroNpc = heroNpc;
                }
            }

            if (!isNewPick)
                return;

            OnPickDetected(heroNpc, detectSource, gameState, strategyTime);
        }

        private void OnPickDetected(string realHeroNpc, string detectSource, string gameState, bool strategyTime)
        {
            // Не пишем реального героя в лог - окно с логами может попадать в стрим.
            _log($"FakePick: пик зафиксирован (источник: {detectSource}, этап: {gameState.Replace("DOTA_GAMERULES_STATE_", "")})");

            if (!_config.MuteGameDuringPickPhase && !_isMuted)
            {
                // Режим "глушить только в момент пика": глушим сейчас и отпускаем через несколько секунд.
                if (MuteGame("момент пика"))
                {
                    _muteFromPickMoment = true;

                    if (_muteMode == MuteModeEndpoint)
                    {
                        // Endpoint-мьют глушит и фейк тоже - играем его после снятия мьюта
                        Task.Delay(PickMomentMuteDuration).ContinueWith(_ =>
                        {
                            if (_muteFromPickMoment)
                            {
                                _muteFromPickMoment = false;
                                UnmuteGame("момент пика прошёл");
                                PlayFakeSound(realHeroNpc);
                            }
                        });
                    }
                    else
                    {
                        // Session/Mixer/Obs глушат только игру - фейк слышен сразу
                        PlayFakeSound(realHeroNpc);
                        Task.Delay(PickMomentMuteDuration).ContinueWith(_ =>
                        {
                            if (_muteFromPickMoment)
                            {
                                _muteFromPickMoment = false;
                                UnmuteGame("момент пика прошёл");
                            }
                        });
                    }

                    return;
                }
            }
            else if (_muteMode == MuteModeEndpoint)
            {
                _pickCovered = true;

                if (strategyTime && _isMuted)
                {
                    // Поздний детект (GSI отдал героя только на стратегии): сейчас идёт
                    // ревил с настоящими пик-звуками - держим тишину, фейк после неё.
                    if (_pendingUnmute)
                    {
                        // хвост уже запланирован переходом - подставляем героя фейка
                        if (string.IsNullOrEmpty(_pendingFakeNpc))
                            _pendingFakeNpc = realHeroNpc;
                    }
                    else
                    {
                        _log($"FakePick: держим тишину {RevealMuteTail.TotalSeconds:F0} секунд (ревил пиков), затем фейк");
                        ScheduleEndpointUnmute(RevealMuteTail, playFake: true, heroNpc: realHeroNpc);
                    }
                }
                else
                {
                    // Ранний детект: настоящий пик-звук уже прошёл в тишине -
                    // снимаем мьют и сразу уходим фейком.
                    CancelPendingUnmute();
                    _fakePlayed = true;
                    if (_isMuted)
                    {
                        UnmuteGame("фейк в момент пика");
                    }
                    PlayFakeSound(realHeroNpc);
                }
            }
            else if (_muteMode == MuteModeObs)
            {
                // OBS-режим: в стрим-микшере заглушены источники с звуком игры.
                // Настоящий пик-звук звучит СЕЙЧАС (ревил) - держим тишину,
                // он полностью уходит в неё. Затем возвращаем источники в эфир
                // и параллельно играем фейк - он звучит чисто, без наложения.
                _pickCovered = true;

                int gen;
                lock (_stateLock)
                {
                    _pendingUnmute = true;
                    gen = ++_pendingGeneration;
                }

                _log($"FakePick: держим тишину {ObsUnmuteDelay.TotalSeconds:F0} секунд (гасим настоящий пик), затем фейк");

                Task.Delay(ObsUnmuteDelay).ContinueWith(_ =>
                {
                    lock (_stateLock)
                    {
                        if (_pendingGeneration != gen || !_pendingUnmute)
                            return; // отменили (стоп/новый матч)
                        _pendingUnmute = false;
                    }

                    if (_muteMode != MuteModeObs || !_isMuted)
                        return;

                    UnmuteGame("пауза после пика прошла");
                    PlayFakeSound(realHeroNpc);
                });
            }
            else if (_muteMode == MuteModeMixer)
            {
                // Mixer-режим: глушилась только дота, фейк слышен без всяких окон.
                // Играем фейк сразу и держим доту заглушенной ещё MixerPostPickTail.
                _pickCovered = true;
                _log($"FakePick: держу доту заглушенной ещё {MixerPostPickTail.TotalSeconds:F0} секунд, затем верну громкость");

                Task.Delay(MixerPostPickTail).ContinueWith(_ =>
                {
                    // восстанавливаем, только если это всё ещё актуально
                    if (_muteMode == MuteModeMixer && _isMuted)
                    {
                        UnmuteGame("пауза после пика прошла");
                    }
                });

                PlayFakeSound(realHeroNpc);
            }
            else
            {
                PlayFakeSound(realHeroNpc);
            }
        }

        private void PlayFakeSound(string realHeroNpc)
        {
            var candidates = ScanSoundFiles()
                .Where(f => !string.Equals(f.NpcName, realHeroNpc, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (candidates.Count > 1)
            {
                candidates = candidates.Where(f => !string.Equals(f.NpcName, _lastFakeNpc, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            if (candidates.Count == 0)
            {
                if (!_noSoundsWarned)
                {
                    _noSoundsWarned = true;
                    _log($"FakePick: не нашлось фейк-звука (реальный герой совпадает со всем пулом или папка пуста): {SoundsFolderPath}");
                }
                return;
            }

            var fake = candidates[Random.Shared.Next(candidates.Count)];
            _lastFakeNpc = fake.NpcName;
            PlayFile(fake);
            _log($"FakePick: в стрим уходит фейк - {DotaHeroes.GetDisplayName(fake.NpcName)}");
        }

        private void PlayFile(SoundFile sound)
        {
            RunOnUi(() =>
            {
                try
                {
                    if (_player == null)
                    {
                        _player = new MediaPlayer();
                        _player.MediaFailed += (s, e) =>
                            _log($"FakePick: не удалось воспроизвести {Path.GetFileName(sound.FilePath)}: {e.ErrorException?.Message}");
                    }

                    _player.Stop();
                    _player.Open(new Uri(sound.FilePath, UriKind.Absolute));
                    _player.Volume = Math.Clamp(_config.FakePickVolume, 0, 100) / 100.0;
                    _player.Play();
                }
                catch (Exception ex)
                {
                    _log($"FakePick: ошибка воспроизведения: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Планирует снятие endpoint-мьюта через delay; при playFake после снятия
        /// играется фейк heroNpc. Новое планирование заменяет предыдущее.
        /// </summary>
        private void ScheduleEndpointUnmute(TimeSpan delay, bool playFake, string heroNpc)
        {
            int gen;
            lock (_stateLock)
            {
                _pendingUnmute = true;
                _pendingFakeNpc = heroNpc ?? "";
                gen = ++_pendingGeneration;
            }

            Task.Delay(delay).ContinueWith(_ =>
            {
                bool doFake;
                string fakeNpc;
                lock (_stateLock)
                {
                    if (_pendingGeneration != gen || !_pendingUnmute)
                        return; // планирование заменили или отменили
                    _pendingUnmute = false;
                    doFake = playFake;
                    fakeNpc = _pendingFakeNpc;
                }

                UnmuteGame("пауза после ревила пиков");
                if (doFake && !string.IsNullOrEmpty(fakeNpc))
                {
                    lock (_stateLock)
                    {
                        _fakePlayed = true;
                    }
                    PlayFakeSound(fakeNpc);
                }
            });
        }

        /// <summary>Отменяет запланированное снятие endpoint-мьюта (если было).</summary>
        private void CancelPendingUnmute()
        {
            lock (_stateLock)
            {
                _pendingGeneration++;
                _pendingUnmute = false;
                _pendingFakeNpc = "";
            }
        }

        private bool MuteGame(string reason)
        {
            lock (_muteLock)
            {
                if (_isMuted)
                    return true;

                // Не спавним помощника на каждый GSI-пакет: если мьют не удался,
                // повторяем попытку не чаще раза в 2 секунды.
                if ((DateTime.Now - _lastMuteAttempt) < MuteAttemptInterval)
                    return false;
                _lastMuteAttempt = DateTime.Now;

                string failDetails = "";

                // Шаг 0: OBS - глушим источники звука игры в СТРИМ-микшере.
                // Системный звук не трогается: стример слышит игру как обычно,
                // зрители - нет. Фейк (через звук рабочего стола) слышен сразу
                // после возврата источников в эфир.
                var obsSources = GetObsSources();
                if (obsSources.Length > 0)
                {
                    // Подключаемся к OBS сами - кнопка не обязательна
                    if (!_obs.EnsureConnected(_config.ObsHost, _config.ObsPassword, out string connectError))
                    {
                        failDetails = $"OBS: {connectError}. ";
                    }
                    else
                    {
                        var failed = new List<string>();
                        foreach (var src in obsSources)
                        {
                            if (_obs.SetInputMute(src, true, out string srcError))
                                continue;
                            failed.Add($"{src}: {srcError}");
                        }

                        if (failed.Count == 0)
                        {
                            _isMuted = true;
                            _muteMode = MuteModeObs;
                            _lastMuteWasEndpoint = false;
                            _mutedAt = DateTime.Now;
                            _log($"FakePick: источники ({string.Join(", ", obsSources)}) заглушены в OBS ({reason}) - зрители не услышат настоящий пик, стример слышит всё как обычно");
                            return true;
                        }

                        failDetails = $"OBS ({string.Join("; ", failed)}). ";
                    }
                }

                // Шаг 1: хирургический мьют процесса dota2.exe по аудиосессиям.
                bool ok = MuteHelperRunner.TrySetProcessMute(GameProcessName, true, out string error);
                if (ok)
                {
                    _isMuted = true;
                    _muteMode = MuteModeSession;
                    _lastMuteWasEndpoint = false;
                    _mutedAt = DateTime.Now;
                    _log($"FakePick: звук Dota 2 заглушен ({reason}) - настоящий пик не попадёт в стрим");
                    return true;
                }

                // Шаг 2: ползунок Dota 2 в микшере громкости (если сессии недоступны).
                if (MixerVolumeController.TryMuteDota(out _mixerOriginalVolume, out string mixerError))
                {
                    _isMuted = true;
                    _muteMode = MuteModeMixer;
                    _lastMuteWasEndpoint = false;
                    _mutedAt = DateTime.Now;
                    _log($"FakePick: Dota 2 заглушена через микшер (было {_mixerOriginalVolume}%) ({reason})");
                    return true;
                }

                // Шаг 3 (fallback): глушим все устройства вывода целиком.
                if (_config.MuteGameDuringPickPhase)
                {
                    bool endpointOk = MuteHelperRunner.TrySetEndpointsMute(true, out string endpointError);
                    if (endpointOk)
                    {
                        _isMuted = true;
                        _muteMode = MuteModeEndpoint;
                        _lastMuteWasEndpoint = true;
                        _mutedAt = DateTime.Now;
                        _log($"FakePick: сессии игры недоступны ({error}), поэтому заглушена вся аудиосистема ({reason}). Звук вернётся на стратегическом времени");
                        return true;
                    }

                    error = $"{error}; микшер тоже не сработал: {mixerError}";
                }

                if ((DateTime.Now - _lastMuteFailLog) > MuteRetryInterval)
                {
                    _lastMuteFailLog = DateTime.Now;
                    _log($"FakePick: не удалось заглушить игру ({reason}): {failDetails}{error}. Снайперы могут услышать настоящий пик!");
                }

                return false;
            }
        }

        private bool UnmuteGame(string reason)
        {
            lock (_muteLock)
            {
                bool wasMuted = _isMuted;
                int mode = _muteMode;
                _isMuted = false;
                _muteMode = MuteModeNone;
                _muteFromPickMoment = false;
                _pendingUnmute = false;

                if (!wasMuted)
                    return true;

                bool ok;
                if (mode == MuteModeEndpoint)
                {
                    ok = MuteHelperRunner.TrySetEndpointsMute(false, out string endpointError);
                }
                else if (mode == MuteModeMixer)
                {
                    ok = MixerVolumeController.TryRestoreDota(_mixerOriginalVolume, out string mixerError);
                }
                else if (mode == MuteModeObs)
                {
                    ok = true;
                    var errors = new List<string>();
                    if (!_obs.EnsureConnected(_config.ObsHost, _config.ObsPassword, out string connectError))
                    {
                        ok = false;
                        errors.Add(connectError);
                    }
                    else
                    {
                        foreach (var src in GetObsSources())
                        {
                            if (_obs.SetInputMute(src, false, out string srcError))
                                continue;
                            ok = false;
                            errors.Add($"{src}: {srcError}");
                        }
                    }

                    if (errors.Count > 0)
                        _log($"FakePick: не удалось вернуть источники ({string.Join("; ", errors)})");
                }
                else
                {
                    ok = MuteHelperRunner.TrySetProcessMute(GameProcessName, false, out string sessionError);
                }

                if (ok)
                {
                    _log($"FakePick: звук возвращён ({reason})");
                }
                else
                {
                    _log($"FakePick: не удалось вернуть звук ({reason}) - проверь громкость вручную");
                }
                return ok;
            }
        }

        private void EnsureUnmuted()
        {
            CancelPendingUnmute();

            if (!_isMuted)
                return;

            UnmuteGame("фича выключена");
        }

        private void WatchdogCheck()
        {
            try
            {
                if (_isMuted && DateTime.Now - _mutedAt > MaxMuteDuration)
                {
                    UnmuteGame("защита от залипания мьюта");
                }
            }
            catch { /* таймер на фоне - игнорируем */ }
        }

        private void RunOnUi(Action action)
        {
            var app = Application.Current;
            if (app == null)
                return;

            if (app.Dispatcher.CheckAccess())
                action();
            else
                app.Dispatcher.InvokeAsync(action);
        }

        private List<SoundFile> ScanSoundFiles()
        {
            var result = new List<SoundFile>();
            try
            {
                var folder = SoundsFolderPath;
                if (!Directory.Exists(folder))
                    return result;

                foreach (var file in Directory.GetFiles(folder))
                {
                    var ext = Path.GetExtension(file).ToLowerInvariant();
                    if (!AudioExtensions.Contains(ext))
                        continue;

                    string baseName = Path.GetFileNameWithoutExtension(file).Trim();
                    if (string.IsNullOrEmpty(baseName))
                        continue;

                    string npc = ResolveNpcName(baseName);
                    if (npc != null)
                    {
                        result.Add(new SoundFile { FilePath = file, NpcName = npc });
                    }
                }
            }
            catch (Exception ex)
            {
                _log($"FakePick: не удалось прочитать папку звуков: {ex.Message}");
            }

            return result;
        }

        /// <summary>Имя файла -> npc-имя героя. Понимает и полные npc-имена, и русские/английские названия героев.</summary>
        private static string ResolveNpcName(string baseName)
        {
            if (baseName.StartsWith("npc_dota_hero_", StringComparison.OrdinalIgnoreCase))
                return baseName.ToLowerInvariant();

            if (DotaHeroes.DisplayNameToNpc.TryGetValue(baseName, out string byDisplay))
                return byDisplay;

            // "Axe" или "axe" -> npc_dota_hero_axe
            string candidate = "npc_dota_hero_" + baseName.ToLowerInvariant().Replace(" ", "_");
            return DotaHeroes.NpcToDisplayName.ContainsKey(candidate) ? candidate : null;
        }

        /// <summary>
        /// Список источников OBS для глушения (поле может содержать несколько имён через |).
        /// </summary>
        private string[] GetObsSources()
        {
            return (_config.ObsGameSource ?? "")
                .Split('|')
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToArray();
        }

        private static string NormalizeNpcName(string gsiHeroName)
        {
            var name = gsiHeroName?.Trim().ToLowerInvariant();
            return string.IsNullOrEmpty(name) ? null : name;
        }

        private sealed class SoundFile
        {
            public string FilePath { get; set; }
            public string NpcName { get; set; }
        }
    }
}
