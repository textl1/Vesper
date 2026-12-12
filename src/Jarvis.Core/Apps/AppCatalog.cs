using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Jarvis.Core.Config;
using Jarvis.Core.Text;

namespace Jarvis.Core.Apps
{
    /// <summary>
    /// </summary>
    public static class AppCatalog
    {
        // (aliases, target, name). Порядок важен: первым срабатывает верхний.
        public static readonly (string[] Aliases, string Target, string Name)[] Apps = {
            (new[]{"контр-страйк","контрстрайк","контр","страйк","кс","ксго","cs","cs2","csgo","counter","counter-strike","каэс"}, "steam://rungameid/730", "Counter-Strike 2"),
            (new[]{"стим","steam"}, "steam://open/main", "Steam"),
            (new[]{"дискорд","discord"}, "discord://", "Discord"),
            (new[]{"телеграм","телега","telegram"}, "tg://", "Telegram"),
            (new[]{"спотифай","спотик","spotify"}, "spotify:", "Spotify"),
            (new[]{"эпик","epic"}, "com.epicgames.launcher://", "Epic Games"),
            (new[]{"хром","chrome"}, "chrome", "Chrome"),
            (new[]{"эдж","edge"}, "msedge", "Edge"),
            (new[]{"файрфокс","firefox"}, "firefox", "Firefox"),
            (new[]{"браузер"}, "https://www.google.com", "браузер"),
            (new[]{"калькулятор"}, "calc", "калькулятор"),
            (new[]{"блокнот","notepad"}, "notepad", "блокнот"),
            (new[]{"проводник"}, "explorer", "проводник"),
            (new[]{"пейнт","paint"}, "mspaint", "Paint"),
            (new[]{"диспетчер"}, "taskmgr", "диспетчер задач"),
            (new[]{"настройки","параметры"}, "ms-settings:", "настройки"),
            (new[]{"терминал","консоль","cmd"}, "cmd", "терминал"),
            (new[]{"ворд","word"}, "winword", "Word"),
            (new[]{"эксель","excel"}, "excel", "Excel"),
            (new[]{"пауэрпоинт","powerpoint","павер"}, "powerpnt", "PowerPoint"),
            (new[]{"ютуб","ютьюб","youtube"}, "https://www.youtube.com", "YouTube"),
            (new[]{"гугл","google"}, "https://www.google.com", "Google"),
            (new[]{"вконтакте","vk","вк"}, "https://vk.com", "ВКонтакте"),
            (new[]{"яндекс"}, "https://ya.ru", "Яндекс"),
            (new[]{"гитхаб","github"}, "https://github.com", "GitHub"),
            (new[]{"твич","twitch"}, "https://www.twitch.tv", "Twitch"),
            (new[]{"почта","gmail","джимейл"}, "https://mail.google.com", "почту"),
            (new[]{"опера","opera"}, "opera", "Opera"),
            (new[]{"ватсап","whatsapp","вотсап"}, "whatsapp:", "WhatsApp"),
            (new[]{"вайбер","viber"}, "viber://", "Viber"),
            (new[]{"зум","zoom"}, "zoom", "Zoom"),
            (new[]{"скайп","skype"}, "skype:", "Skype"),
            (new[]{"тимс","teams"}, "msteams:", "Teams"),
            (new[]{"битва","battle.net","баттлнет","battlenet"}, "battlenet://", "Battle.net"),
            (new[]{"юбисофт","ubisoft","uplay"}, "uplay://", "Ubisoft Connect"),
            (new[]{"гог","gog"}, "goggalaxy://", "GOG Galaxy"),
            (new[]{"ножницы","snipping"}, "ms-screenclip:", "ножницы"),
            (new[]{"будильник","часы","таймер"}, "ms-clock:", "часы"),
            (new[]{"календарь"}, "outlookcal:", "календарь"),
            (new[]{"магазин","microsoft"}, "ms-windows-store:", "Microsoft Store"),
            (new[]{"фото","галерея"}, "ms-photos:", "Фотографии"),
            (new[]{"камера","камеру"}, "microsoft.windows.camera:", "камеру"),
            (new[]{"вордпад","wordpad"}, "wordpad", "WordPad"),
            (new[]{"панель"}, "control", "панель управления"),
            (new[]{"устройств"}, "devmgmt.msc", "диспетчер устройств"),
            (new[]{"диски","дисками"}, "diskmgmt.msc", "управление дисками"),
            (new[]{"загрузки","загрузок"}, "shell:Downloads", "загрузки"),
            (new[]{"документы","документов"}, "shell:Personal", "документы"),
            (new[]{"корзина","корзину"}, "shell:RecycleBinFolder", "корзину"),
            (new[]{"компьютер"}, "shell:MyComputerFolder", "этот компьютер"),
            (new[]{"нетфликс","netflix"}, "https://www.netflix.com", "Netflix"),
            (new[]{"кинопоиск"}, "https://www.kinopoisk.ru", "Кинопоиск"),
            (new[]{"переводчик"}, "https://translate.google.com", "переводчик"),
            (new[]{"карты","карту"}, "https://maps.google.com", "карты"),
            (new[]{"диск"}, "https://drive.google.com", "Google Диск"),
            (new[]{"чатгпт","chatgpt"}, "https://chatgpt.com", "ChatGPT"),
            (new[]{"клод","claude"}, "https://claude.ai", "Claude"),
            (new[]{"википедия","википедию"}, "https://ru.wikipedia.org", "Википедию"),
            (new[]{"авито","avito"}, "https://www.avito.ru", "Авито"),
            (new[]{"озон","ozon"}, "https://www.ozon.ru", "Ozon"),
            (new[]{"вайлдберриз","wildberries"}, "https://www.wildberries.ru", "Wildberries"),
        };

        public static readonly HashSet<string> Fillers = new HashSet<string> {
            "пожалуйста","мне","приложение","программу","игру","сайт","веспер","ка","плиз","мою","мой","и","на","в","эту","его"
        };

        /// <summary>Токены фразы без слов-паразитов.</summary>
        public static List<string> Tokens(string s)
        {
            return TextNormalizer.Tokens(s);
        }

        /// <summary>Слово из речи подходит к основе: «стим», «стима», «стиме» → «стим».</summary>
        public static bool Match(string token, string alias)
        {
            if (alias.Length <= 3) return token == alias;
            return token.StartsWith(alias, StringComparison.OrdinalIgnoreCase) && token.Length <= alias.Length + 4;
        }

        private static readonly Dictionary<char, char> TranslitMap = new Dictionary<char, char> {
            ['а']='a', ['б']='b', ['в']='v', ['г']='g', ['д']='d', ['з']='z', ['и']='i', ['й']='y',
            ['к']='k', ['л']='l', ['м']='m', ['н']='n', ['о']='o', ['п']='p', ['р']='r', ['с']='s',
            ['т']='t', ['у']='u', ['ф']='f', ['х']='h', ['ц']='c', ['ы']='y', ['э']='e',
            ['ё']='e', ['ж']='z', ['ч']='c', ['ш']='s', ['щ']='s', ['ъ']='\0', ['ь']='\0',
            ['ю']='y', ['я']='y'
        };

        public static string Translit(string s)
        {
            var sb = new System.Text.StringBuilder();
            foreach (char c in (s ?? "").ToLowerInvariant())
            {
                if (TranslitMap.TryGetValue(c, out char mapped))
                {
                    if (mapped != '\0') sb.Append(mapped);
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }

        public static Dictionary<string, string> UserApps()
        {
            try
            {
                string p = JarvisConfig.Path("jarvis_apps.json");
                if (!File.Exists(p)) return new Dictionary<string, string>();
                var d = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(p));
                return d ?? new Dictionary<string, string>();
            }
            catch { return new Dictionary<string, string>(); }
        }

        /// <summary>Одна программа/игра/сайт из фразы → (что запускать, как назвать) или null.</summary>
        public static (string target, string label)? Resolve(string phrase)
        {
            var toks = Tokens(phrase);
            if (toks.Count == 0) return null;

            // Свои программы проверяются первыми
            foreach (var kv in UserApps())
            {
                var kt = Tokens(kv.Key);
                if (kt.Count > 0 && kt.All(k => toks.Any(t => Match(t, k) || t == k)))
                    return (kv.Value, kv.Key);
            }

            foreach (var (aliases, tgt, name) in Apps)
            {
                if (toks.Any(t => aliases.Any(a => Match(t, a))))
                    return (tgt, name);
            }

            // Домен в тексте
            var dom = toks.FirstOrDefault(t => Regex.IsMatch(t, @"^[a-z0-9\-]+(\.[a-z0-9\-]+)*\.[a-z]{2,}$"));
            if (dom != null) return ($"https://{dom}", dom);

            // Игра в Steam
            var game = Steam.FindGame(string.Join(" ", toks));
            if (game != null) return ($"steam://rungameid/{game.Value.AppId}", game.Value.Name);

            // Ярлык из меню «Пуск»
            var shortcut = StartMenu.FindShortcut(string.Join(" ", toks));
            if (shortcut != null) return (shortcut.Value.Path, shortcut.Value.Name);

            return null;
        }
    }
}
