namespace Jarvis.Core.Text
{
    /// <summary>
    /// </summary>
    public static class RussianPlural
    {
        /// <param name="n">Число</param>
        /// <param name="one">«час», «минута», «процент»</param>
        /// <param name="few">«часа», «минуты», «процента»</param>
        /// <param name="many">«часов», «минут», «процентов»</param>
        public static string Plural(int n, string one, string few, string many)
        {
            n = Math.Abs(n);
            if (11 <= n % 100 && n % 100 <= 14) return many;
            if (n % 10 == 1) return one;
            return 2 <= n % 10 && n % 10 <= 4 ? few : many;
        }
    }
}
