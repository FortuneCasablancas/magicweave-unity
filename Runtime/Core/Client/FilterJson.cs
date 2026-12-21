using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Magicweave
{
    /// <summary>The document filter grammar, hand-written so a number is never written the way the
    /// device's culture or Json.NET's float rules would: <c>field:op:&lt;JSON&gt;</c>, or <c>field:exists</c>.</summary>
    internal static class FilterJson
    {
        // Doubles up to here print as integers; JSON.stringify and the server agree on them (2^53).
        private const double MaxExactInteger = 9007199254740992d;

        // The seven operators; anything else is a bug in the game, not something to send and let the server refuse.
        private static readonly string[] Operators =
        {
            DocumentFilterOperator.Eq, DocumentFilterOperator.Ne, DocumentFilterOperator.Gt, DocumentFilterOperator.Gte,
            DocumentFilterOperator.Lt, DocumentFilterOperator.Lte, DocumentFilterOperator.Exists,
        };

        public static List<string> Serialize(IReadOnlyList<DocumentFilter> filters)
        {
            var list = new List<string>();
            if (filters == null) return list;
            foreach (var f in filters)
            {
                if (f == null || string.IsNullOrEmpty(f.Field) || string.IsNullOrEmpty(f.Op))
                    throw new ArgumentException("a document filter needs a field and an operator", "filters");
                if (Array.IndexOf(Operators, f.Op) < 0)
                    throw new ArgumentException("\"" + f.Op + "\" is not a document filter operator (eq, ne, gt, gte, lt, lte, exists)", "filters");
                list.Add(f.Op == DocumentFilterOperator.Exists
                    ? f.Field + ":exists"
                    : f.Field + ":" + f.Op + ":" + Value(f.Value));
            }
            return list;
        }

        public static string Value(object value)
        {
            if (value == null) return "null";
            var token = value as JToken;
            if (token != null) return Write(token);
            var scalar = Scalar(value);
            if (scalar != null) return scalar;
            return Write(MwJson.ToToken(value)); // a list or a model: NaN refused, whole numbers as integers
        }

        // The JSON of a token, written here and not by Json.NET (MwJson.Serialize prints 2.0 as 2.0, JSON.stringify and
        // the server read 2): objects and arrays recurse, numbers go through Number.
        private static string Write(JToken token)
        {
            var sb = new StringBuilder();
            Write(token, sb);
            return sb.ToString();
        }

        private static void Write(JToken token, StringBuilder sb)
        {
            switch (token.Type)
            {
                case JTokenType.Object:
                    sb.Append('{');
                    bool first = true;
                    foreach (var p in ((JObject)token).Properties())
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append(JsonConvert.ToString(p.Name)).Append(':');
                        Write(p.Value, sb);
                    }
                    sb.Append('}');
                    return;
                case JTokenType.Array:
                    sb.Append('[');
                    bool firstItem = true;
                    foreach (var item in (JArray)token)
                    {
                        if (!firstItem) sb.Append(',');
                        firstItem = false;
                        Write(item, sb);
                    }
                    sb.Append(']');
                    return;
                case JTokenType.Null:
                case JTokenType.Undefined:
                    sb.Append("null");
                    return;
            }
            var v = (JValue)token;
            sb.Append(v.Value == null ? "null" : Scalar(v.Value) ?? v.ToString(Formatting.None)); // a date, a guid, a byte[]: Json.NET's own text
        }

        // null when the type is not one of the scalars this class writes itself.
        private static string Scalar(object value)
        {
            var s = value as string;
            if (s != null) return JsonConvert.ToString(s);
            if (value is bool) return (bool)value ? "true" : "false";
            if (value is long) return ((long)value).ToString(CultureInfo.InvariantCulture);
            if (value is int) return ((int)value).ToString(CultureInfo.InvariantCulture);
            if (value is short) return ((short)value).ToString(CultureInfo.InvariantCulture);
            if (value is byte) return ((byte)value).ToString(CultureInfo.InvariantCulture);
            if (value is sbyte) return ((sbyte)value).ToString(CultureInfo.InvariantCulture);
            if (value is ushort) return ((ushort)value).ToString(CultureInfo.InvariantCulture);
            if (value is uint) return ((uint)value).ToString(CultureInfo.InvariantCulture);
            if (value is ulong) return ((ulong)value).ToString(CultureInfo.InvariantCulture);
            if (value is decimal) return Number((decimal)value);
            if (value is double) return Number((double)value);
            // A float is its own shortest round-trip form (0.1f is 0.1), not the double it widens to (0.10000000149011612).
            if (value is float) return Number(double.Parse(((float)value).ToString("R", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture));
            return null;
        }

        private static string Number(decimal d)
        {
            var text = d.ToString(CultureInfo.InvariantCulture);
            if (text.IndexOf('.') >= 0) text = text.TrimEnd('0').TrimEnd('.'); // 100.0m is 100, 1.50m is 1.5
            return text == "-0" ? "0" : text;
        }

        private static string Number(double d)
        {
            if (double.IsNaN(d) || double.IsInfinity(d))
                throw new ArgumentException("a filter value cannot be NaN or Infinity", "filters");
            if (Math.Floor(d) == d && Math.Abs(d) <= MaxExactInteger)
                return ((long)d).ToString(CultureInfo.InvariantCulture); // 100.0 is written 100; -0 is 0
            return d.ToString("R", CultureInfo.InvariantCulture);
        }
    }
}
