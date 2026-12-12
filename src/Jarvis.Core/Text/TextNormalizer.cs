using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Jarvis.Core.Text
{
    /// <summary>
    /// </summary>
    public static class TextNormalizer
    {
        public static readonly HashSet<string> Fillers = new HashSet<string> {
            "пожалуйста", "мне", "приложение", "программу", "игру", "сайт", "веспер", "ка", "плиз", "мою", "мой",
            "и", "на", "в", "эту", "его"
        };

        private static readonly Dictionary<string, int> Units = new Dictionary<string, int> {
            ["ноль"]=0, ["один"]=1, ["одну"]=1, ["одна"]=1, ["одно"]=1, ["два"]=2, ["две"]=2, ["три"]=3,
            ["четыре"]=4, ["пять"]=5, ["шесть"]=6, ["семь"]=7, ["восемь"]=8, ["девять"]=9, ["десять"]=10,
            ["одиннадцать"]=11, ["двенадцать"]=12, ["тринадцать"]=13, ["четырнадцать"]=14, ["пятнадцать"]=15,
            ["шестнадцать"]=16, ["семнадцать"]=17, ["восемнадцать"]=18, ["девятнадцать"]=19
        };

        private static readonly Dictionary<string, int> Tens = new Dictionary<string, int> {
            ["двадцать"]=20, ["тридцать"]=30, ["сорок"]=40, ["пятьдесят"]=50, ["шестьдесят"]=60,
            ["семьдесят"]=70, ["восемьдесят"]=80, ["девяносто"]=90
        };

        private static readonly Dictionary<char, char> TranslitMap = new Dictionary<char, char> {
            ['а']='a', ['б']='b', ['в']='v', ['г']='g', ['д']='d', ['з']='z', ['и']='i', ['й']='y',
            ['к']='k', ['л']='l', ['м']='m', ['н']='n', ['о']='o', ['п']='p', ['р']='r', ['с']='s',
            ['т']='t', ['у']='u', ['ф']='f', ['х']='h', ['ц']='c', ['ы']='y', ['э']='e',
            ['ё']='e', ['ж']='z', ['ч']='c', ['ш']='s', ['щ']='s', ['ъ']='\0', ['ь']='\0',
            ['ю']='y', ['я']='y'
        };

        /// <summary>Разбивает фразу на токены, убирая слова-паразиты.</summary>
        public static List<string> Tokens(string s)
        {
            var result = new List<string>();
            foreach (System.Text.RegularExpressions.Match m in Regex.Matches(s.ToLowerInvariant(), @"[a-zа-яё0-9.\-]+"))
            {
                string w = m.Value;
                if (!Fillers.Contains(w)) result.Add(w);
            }
            return result;
        }

        /// <summary>Транслитерация кириллицы в латиницу.</summary>
        public static string Translit(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s.ToLowerInvariant())
            {
                if (TranslitMap.TryGetValue(c, out char mapped))
                {
                    if (mapped != '\0') sb.Append(mapped);
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>Заменяет числа словами на цифры: «двадцать пять минут» → «25 минут».</summary>
        public static string Digits(string t)
        {
            var words = t.Split(' ');
            var outList = new List<string>();
            for (int i = 0; i < words.Length; i++)
            {
                string w = words[i];
                if (w == "сто") outList.Add("100");
                else if (Tens.TryGetValue(w, out int tensVal))
                {
                    int n = tensVal;
                    if (i + 1 < words.Length && Units.TryGetValue(words[i + 1], out int unitVal) && unitVal >= 1 && unitVal <= 9)
                    {
                        n += unitVal;
                        i++;
                    }
                    outList.Add(n.ToString());
                }
                else if (Units.TryGetValue(w, out int unitVal)) outList.Add(unitVal.ToString());
                else outList.Add(w);
            }
            return string.Join(" ", outList);
        }

        /// <summary>Нормализация: ё→е, убрать знаки, сжать пробелы, привести к нижнему регистру.</summary>
        public static string Norm(string s)
        {
            s = (s ?? "").ToLowerInvariant().Replace('ё', 'е');
            s = Regex.Replace(s, @"[^\w\s]", " ");
            s = Regex.Replace(s, @"\s+", " ").Trim();
            return s;
        }

        /// <summary>Убирает слова-паразиты в начале и конце.</summary>
        public static string StripFill(string s)
        {
            s = Regex.Replace(s, @"^(?:(?:пожалуйста|давай|ну|а|включи|запусти|активируй|сделай|врубай|поставь|выполни|веспер)\s+)+", "");
            s = Regex.Replace(s, @"(?:\s+(?:пожалуйста|плиз|давай|сейчас|пж))+$", "");
            return s.Trim();
        }
    }
}
