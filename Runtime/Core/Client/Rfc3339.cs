using System;

namespace Magicweave
{
    /// <summary>
    /// A strict RFC 3339 date-time reader for <c>WhyNotBuyable</c>. The offset is mandatory
    /// (<c>Z</c> or <c>+HH:MM</c>): a time with no offset is not an instant, so it is unparseable and blocks
    /// nothing. Every field is range-checked (month 13, Feb 31, hour 24 and second 60 are all unparseable).
    /// Own code, invariant by construction: no <c>DateTime.Parse</c>, no culture, no device clock.
    /// </summary>
    internal static class Rfc3339
    {
        /// <summary>100-nanosecond ticks per millisecond.</summary>
        public const long TicksPerMs = 10000;

        /// <summary>The instant as ticks (100 ns) since 1970-01-01T00:00:00Z, or false when the text is not an
        /// RFC 3339 date-time with an offset. Fractions beyond 7 digits are truncated.</summary>
        public static bool TryParse(string s, out long ticks)
        {
            ticks = 0;
            if (s == null || s.Length < 20) return false;
            int i = 0;
            int year, month, day, hour, minute, second;
            if (!Digits(s, ref i, 4, out year) || !Lit(s, ref i, '-')) return false;
            if (!Digits(s, ref i, 2, out month) || !Lit(s, ref i, '-')) return false;
            if (!Digits(s, ref i, 2, out day)) return false;
            if (i >= s.Length || (s[i] != 'T' && s[i] != 't')) return false;
            i++;
            if (!Digits(s, ref i, 2, out hour) || !Lit(s, ref i, ':')) return false;
            if (!Digits(s, ref i, 2, out minute) || !Lit(s, ref i, ':')) return false;
            if (!Digits(s, ref i, 2, out second)) return false;

            long fraction = 0;
            if (i < s.Length && s[i] == '.')
            {
                i++;
                int start = i, used = 0;
                while (i < s.Length && s[i] >= '0' && s[i] <= '9')
                {
                    if (used < 7) { fraction = fraction * 10 + (s[i] - '0'); used++; }
                    i++;
                }
                if (i == start) return false;
                for (; used < 7; used++) fraction *= 10;
            }

            long offsetMinutes;
            if (i >= s.Length) return false; // no offset
            if (s[i] == 'Z' || s[i] == 'z')
            {
                i++;
                offsetMinutes = 0;
            }
            else if (s[i] == '+' || s[i] == '-')
            {
                int sign = s[i] == '-' ? -1 : 1;
                i++;
                int oh, om;
                if (!Digits(s, ref i, 2, out oh) || !Lit(s, ref i, ':') || !Digits(s, ref i, 2, out om)) return false;
                if (oh > 23 || om > 59) return false;
                offsetMinutes = sign * (oh * 60L + om);
            }
            else return false;
            if (i != s.Length) return false;

            if (year < 1 || month < 1 || month > 12 || day < 1 || day > DaysIn(year, month)) return false;
            if (hour > 23 || minute > 59 || second > 59) return false;

            long days = DaysFromCivil(year, month, day);
            long seconds = days * 86400L + hour * 3600L + minute * 60L + second - offsetMinutes * 60L;
            ticks = seconds * 10000000L + fraction;
            return true;
        }

        private static bool Digits(string s, ref int i, int count, out int value)
        {
            value = 0;
            if (i + count > s.Length) return false;
            for (int k = 0; k < count; k++)
            {
                char c = s[i + k];
                if (c < '0' || c > '9') return false;
                value = value * 10 + (c - '0');
            }
            i += count;
            return true;
        }

        private static bool Lit(string s, ref int i, char c)
        {
            if (i >= s.Length || s[i] != c) return false;
            i++;
            return true;
        }

        private static int DaysIn(int year, int month)
        {
            switch (month)
            {
                case 2: return (year % 4 == 0 && (year % 100 != 0 || year % 400 == 0)) ? 29 : 28;
                case 4: case 6: case 9: case 11: return 30;
                default: return 31;
            }
        }

        // Days since 1970-01-01 of a proleptic Gregorian date (Howard Hinnant's days_from_civil).
        private static long DaysFromCivil(int y, int m, int d)
        {
            long yy = m <= 2 ? y - 1 : y;
            long era = (yy >= 0 ? yy : yy - 399) / 400;
            long yoe = yy - era * 400;
            long doy = (153 * (m + (m > 2 ? -3 : 9)) + 2) / 5 + d - 1;
            long doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
            return era * 146097 + doe - 719468;
        }
    }
}
