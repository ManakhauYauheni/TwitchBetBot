using System;
using System.Collections.Generic;
using System.Threading;
using OBSWebsocketDotNet;

namespace TwitchBetBot.Services
{
    /// <summary>
    /// Управление источниками звука в OBS через obs-websocket (порт 4455).
    /// Анти-снайпер глушит источник с игровым звуком в СТРИМ-микшере:
    /// системный звук не трогается, стример слышит игру как обычно,
    /// а зрители настоящий пик не слышат.
    /// </summary>
    public sealed class ObsMuteController
    {
        private readonly object _lock = new object();
        private OBSWebsocket _client;
        private string _host;
        private string _password;

        /// <summary>Подключиться к OBS. sources - имена всех источников (для выбора нужного).</summary>
        public bool Connect(string host, string password, out string error, out List<string> sources)
        {
            lock (_lock)
            {
                sources = new List<string>();
                error = null;
                try
                {
                    if (string.IsNullOrWhiteSpace(host))
                    {
                        error = "не указан адрес OBS websocket (по умолчанию ws://127.0.0.1:4455)";
                        return false;
                    }

                    string url = host.StartsWith("ws://") || host.StartsWith("wss://")
                        ? host
                        : "ws://" + host;

                    var client = new OBSWebsocket();
                    client.ConnectAsync(url, password ?? "");

                    // ConnectAsync возвращает управление сразу - ждём идентификации
                    for (int i = 0; i < 33; i++)
                    {
                        if (client.IsConnected && client.IsIdentified)
                            break;
                        Thread.Sleep(150);
                    }

                    if (!client.IsConnected || !client.IsIdentified)
                    {
                        client.Disconnect();
                        error = "не удалось подключиться к OBS (проверь: OBS запущен, в нём включён WebSocket-сервер - Инструменты -> WebSocket Server Settings, порт и пароль верны)";
                        return false;
                    }

                    _client = client;
                    _host = url;
                    _password = password ?? "";

                    try
                    {
                        var inputs = client.GetInputList(null);
                        if (inputs != null)
                        {
                            foreach (var input in inputs)
                                sources.Add(input.InputName);
                        }
                    }
                    catch
                    {
                        // список источников не критичен для подключения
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

        /// <summary>Подключиться, если соединения ещё нет (безопасно вызывать многократно).</summary>
        public bool EnsureConnected(string host, string password, out string error)
        {
            lock (_lock)
            {
                if (_client != null && _client.IsConnected)
                {
                    error = null;
                    return true;
                }

                return Connect(host, password, out error, out _);
            }
        }

        /// <summary>Заглушить/вернуть звук конкретного источника в OBS.</summary>
        public bool SetInputMute(string sourceName, bool mute, out string error)
        {
            lock (_lock)
            {
                error = null;
                try
                {
                    if (string.IsNullOrWhiteSpace(sourceName))
                    {
                        error = "не указано имя источника звука игры в OBS";
                        return false;
                    }

                    if (!EnsureConnected(out error))
                        return false;

                    _client.SetInputMute(sourceName, mute);
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    _client = null; // соединение могло умереть - переподключимся при следующем вызове
                    return false;
                }
            }
        }

        private bool EnsureConnected(out string error)
        {
            if (_client != null && _client.IsConnected)
            {
                error = null;
                return true;
            }

            return Connect(_host, _password, out error, out _);
        }
    }
}
