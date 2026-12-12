using Jarvis.Core.Text;

namespace Jarvis.Core.Text
{
    /// <summary>
    /// </summary>
    public static class Temperature
    {
        public static string Temp(double t)
        {
            int n = (int)Math.Round(t);
            if (n == 0) return "ноль градусов";
            string sign = n > 0 ? "плюс" : "минус";
            return $"{sign} {Math.Abs(n)} {RussianPlural.Plural(n, "градус", "градуса", "градусов")}";
        }
    }
}
