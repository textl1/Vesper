using System;
using Jarvis.Core.Ai;
using Jarvis.Core.Audio;
using Jarvis.Core.Commands;
using Jarvis.Core.Features;

namespace Jarvis.CSharp
{
    /// <summary>
    /// Проверка модуля микрофона + основной цикл маршрутизации команд.
    /// </summary>
    public static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.WriteLine("Веспер (C#) — запуск");

            var plus = new PlusFeatures();

            // LLM для свободных формулировок: ключ — в переменной окружения LLM_API_KEY,
            // URL/модель — LLM_URL/LLM_MODEL, иначе Groq + openai/gpt-oss-120b (внутри AiIntentClient)
            string? key = Environment.GetEnvironmentVariable("LLM_API_KEY");
            if (!string.IsNullOrWhiteSpace(key))
            {
                var ai = new AiIntentClient(key);   // URL явно не передаётся — не затираем env/Groq
                CommandHandler.SetAi(ai);
                Console.WriteLine($"LLM: {ai.Model} ({ai.Url})");
            }
            else
                Console.WriteLine("LLM_API_KEY не задан: свободные фразы останутся без ответа.");

            try
            {
                using var mic = new JarvisMicrophone();
                var info = mic.ApiInfo();
                Console.WriteLine($"Микрофон: {info["mic"] ?? "не найден"}");
                Console.WriteLine($"Модель:  {info["model"]}");
                Console.WriteLine($"Ключ:    {(info["key"] as bool? == true ? "задан" : "нет")}");
                Console.WriteLine();

                Console.WriteLine("Устройства ввода:");
                var devs = mic.ApiDevices();
                if (devs.TryGetValue("devices", out var d) && d is System.Collections.IEnumerable list)
                {
                    foreach (var name in list)
                        Console.WriteLine($"  • {name}");
                }

                Console.WriteLine();
                Console.WriteLine("Тестирование микрофона (5 сек)...");
                var test = mic.ApiTest(new System.Collections.Generic.Dictionary<string, object> { ["secs"] = 5.0 });
                foreach (var kv in test)
                    Console.WriteLine($"  {kv.Key}: {kv.Value}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Ошибка: {ex.Message}");
                Environment.ExitCode = 1;
            }

            MainLoop(plus);
        }

        /// <summary>Основной цикл: ввод → маршрутизация команд → озвучка ответа.</summary>
        private static void MainLoop(PlusFeatures plus)
        {
            Console.WriteLine();
            Console.WriteLine("Основной цикл (exit — выход):");
            while (true)
            {
                Console.Write("> ");
                var line = Console.ReadLine();
                if (line == null || line.Trim().Equals("exit", StringComparison.OrdinalIgnoreCase))
                    break;

                string reply;
                try
                {
                    reply = CommandHandler.Route(line) ?? "Не понял команду.";
                }
                catch (Exception ex)
                {
                    reply = "Не получилось выполнить команду: " + ex.Message;
                }

                Console.WriteLine(reply);
                plus.Speak(reply);
            }
        }
    }
}
