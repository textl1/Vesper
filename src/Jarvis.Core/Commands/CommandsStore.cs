using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jarvis.Core.Config;

namespace Jarvis.Core.Commands
{
    /// <summary>
    /// </summary>
    public sealed class CommandsStore
    {
        private readonly string _fileName;
        private readonly object _lock = new object();
        private DateTime _mtime = DateTime.MinValue;
        private List<CommandDefinition> _items = new List<CommandDefinition>();
        private string _err = "";

        public string DefaultHelp => "Свои команды. У каждой: name (название), phrases (что говорить), steps (шаги по порядку). " +
            "Необязательно: reply (что ответить в начале), confirm: true (переспросить «да» перед запуском), enabled: false (выключить), " +
            "app (слово из заголовка окна, например youtube: команда сработает, только когда активно такое окно). " +
            "Шаги: {\"open\": \"стим и дискорд\"}, {\"close\": \"дискорд\"}, {\"url\": \"https://…\"}, {\"keys\": \"ctrl+shift+t\", \"times\": 1}, " +
            "{\"type\": \"текст\"}, {\"wait\": 2}, {\"say\": \"фраза\"}, {\"time\": true}, {\"date\": true}, {\"weather\": true}, " +
            "{\"volume\": 40}, {\"brightness\": 50}, {\"click\": \"left|right|double\"}, {\"scroll\": \"down\", \"amount\": 5}, " +
            "{\"timer\": \"10 минут\"}, {\"run\": \"notepad.exe\"}, {\"system\": \"lock|sleep|monitor_off\"}. " +
            "Файл перечитывается сам, перезапускать Веспера не нужно.";

        public CommandsStore(string fileName = "jarvis_commands.json")
        {
            _fileName = fileName;
        }

        public List<CommandDefinition> GetCommands()
        {
            lock (_lock)
            {
                string p = JarvisConfig.Path(_fileName);
                try
                {
                    if (!File.Exists(p))
                    {
                        var def = new CommandsFile {
                            _help = DefaultHelp,
                            Commands = new List<CommandDefinition> {
                                new CommandDefinition { Name="Доброе утро", Phrases=new List<string>{"доброе утро","утро","я проснулся"},
                                    Steps=new List<Dictionary<string,object>>{
                                        new Dictionary<string,object>{{"say","Доброе утро, сэр."}},
                                        new Dictionary<string,object>{{"time",true}},
                                        new Dictionary<string,object>{{"weather",true}}
                                    }},
                                new CommandDefinition { Name="Игровой режим", Phrases=new List<string>{"игровой режим","режим игры","погнали играть"},
                                    Steps=new List<Dictionary<string,object>>{
                                        new Dictionary<string,object>{{"open","стим и дискорд"}},
                                        new Dictionary<string,object>{{"volume",60}},
                                        new Dictionary<string,object>{{"say","Игровой режим включён. Удачной игры, сэр."}}
                                    }},
                                new CommandDefinition { Name="Режим кино", Phrases=new List<string>{"режим кино","кино режим","кинорежим"},
                                    Steps=new List<Dictionary<string,object>>{
                                        new Dictionary<string,object>{{"brightness",30}},
                                        new Dictionary<string,object>{{"volume",45}},
                                        new Dictionary<string,object>{{"open","ютуб"}},
                                        new Dictionary<string,object>{{"say","Режим кино включён. Приятного просмотра."}}
                                    }},
                                new CommandDefinition { Name="Рабочий режим", Phrases=new List<string>{"рабочий режим","режим работы","пора работать"},
                                    Steps=new List<Dictionary<string,object>>{
                                        new Dictionary<string,object>{{"open","почта и календарь"}},
                                        new Dictionary<string,object>{{"volume",25}},
                                        new Dictionary<string,object>{{"say","Рабочий режим включён."}}
                                    }},
                                new CommandDefinition { Name="Пора спать", Phrases=new List<string>{"пора спать","спокойной ночи"},
                                    Steps=new List<Dictionary<string,object>>{
                                        new Dictionary<string,object>{{"say","Спокойной ночи, сэр. Блокирую компьютер."}},
                                        new Dictionary<string,object>{{"volume",15}},
                                        new Dictionary<string,object>{{"system","lock"}}
                                    }},
                            }
                        };
                        File.WriteAllText(p, JsonSerializer.Serialize(def, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
                            new System.Text.UTF8Encoding(false));
                        _mtime = File.GetLastWriteTimeUtc(p);
                        _items = def.Commands;
                        _err = "";
                        return _items;
                    }

                    DateTime mt = File.GetLastWriteTimeUtc(p);
                    if (_mtime == mt && _items.Count > 0) return _items;

                    string json = File.ReadAllText(p);
                    var d = JsonSerializer.Deserialize<CommandsFile>(json,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    _items = d?.Commands?.Where(c => c != null).ToList() ?? new List<CommandDefinition>();
                    _mtime = mt;
                    _err = "";
                }
                catch (Exception e)
                {
                    _err = e.Message;
                    Console.WriteLine($"jarvis_commands.json не читается: {e.Message}");
                }
                return _items;
            }
        }

        public string Error => _err;

        /// <summary>Сохраняет команды обратно в jarvis_commands.json (атомарно, как _write_cmds в Python).</summary>
        public void SaveAll(List<CommandDefinition> commands)
        {
            lock (_lock)
            {
                string p = JarvisConfig.Path(_fileName);
                var def = new CommandsFile { _help = DefaultHelp, Commands = commands };
                string tmp = p + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(def, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }),
                    new System.Text.UTF8Encoding(false));
                File.Copy(tmp, p, true);
                File.Delete(tmp);
                _mtime = File.GetLastWriteTimeUtc(p);
                _items = commands;
                _err = "";
            }
        }
    }
}
