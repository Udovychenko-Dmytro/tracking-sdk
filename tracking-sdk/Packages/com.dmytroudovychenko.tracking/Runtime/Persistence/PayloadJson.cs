using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Minimal JSON codec for nested payload values. <c>JsonUtility</c> cannot represent heterogeneous
    /// object graphs, so nested maps/lists are flattened to JSON and ride the payload as a normal
    /// <c>"s"</c>-typed string.
    /// </summary>
    /// <remarks>
    /// Supported nodes: <c>IDictionary&lt;string, object&gt;</c> (and non-generic <see cref="IDictionary"/>)
    /// as JSON objects, any other non-string <see cref="IEnumerable"/> as JSON arrays, plus the same scalar
    /// set as the flat payload encoder. Unknown leaves degrade to their invariant string form; numbers
    /// parse back as <c>int</c>/<c>long</c>/<c>double</c>.
    /// </remarks>
    internal static class PayloadJson
    {
        // Depth cap so a cyclic or absurdly deep caller graph fails conversion instead of overflowing the stack.
        private const int MAX_DEPTH = 32;

        /// <summary>Whether the value is a nested structure (map/list) rather than a scalar leaf.</summary>
        public static bool IsNested(object value) => !(value is string) && value is IEnumerable;

        /// <summary>Whether the value is a Count-bearing, already-materialized collection (array,
        /// <see cref="List{T}"/>, dictionary, …) — as opposed to a lazy <see cref="IEnumerable"/> whose
        /// first traversal could block and cannot be safely interrupted on the caller's thread.</summary>
        public static bool IsMaterializedCollection(object value)
        {
            if (value is string) return false;
            if (value is ICollection) return true;
            if (!(value is IEnumerable)) return false;
            foreach (Type interfaceType in value.GetType().GetInterfaces())
            {
                if (interfaceType.IsGenericType && interfaceType.GetGenericTypeDefinition() == typeof(ICollection<>))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Coercion-path serializer with both traversal and output byte budgets. The byte budget
        /// is enforced before each append, so an oversized nested string cannot first allocate a huge JSON
        /// buffer and only then be rejected.</summary>
        public static bool TryToJson(
            object value, int maxItems, int maxUtf8Bytes, bool materializedOnly, out string json)
        {
            json = null;
            try
            {
                int remainingItems = maxItems;
                int remainingUtf8Bytes = maxUtf8Bytes;
                return TryToJson(
                    value, ref remainingItems, ref remainingUtf8Bytes, materializedOnly, out json);
            }
            catch (Exception)
            {
                json = null;
                return false;
            }
        }

        private static bool TryToJson(
            object value, ref int remainingItems, ref int remainingUtf8Bytes, bool materializedOnly,
            out string json)
        {
            json = null;
            if (!IsNested(value)) return false;
            StringBuilder builder = new StringBuilder();
            if (!TryWriteValue(
                builder, value, depth: 0, ref remainingItems, ref remainingUtf8Bytes, materializedOnly))
            {
                return false;
            }
            json = builder.ToString();
            return true;
        }

        /// <summary>Parses a single JSON value; <c>false</c> on malformed input (caller keeps the raw string).</summary>
        public static bool TryParse(string json, out object value)
        {
            value = null;
            if (string.IsNullOrEmpty(json)) return false;
            try
            {
                int position = 0;
                if (!TryParseValue(json, ref position, depth: 0, out value))
                {
                    value = null;
                    return false;
                }
                SkipWhitespace(json, ref position);
                if (position != json.Length)
                {
                    value = null;
                    return false; // trailing garbage — not a single well-formed value
                }
                return true;
            }
            catch (Exception)
            {
                value = null;
                return false;
            }
        }

        private static bool TryWriteValue(
            StringBuilder builder, object value, int depth, ref int remainingItems,
            ref int remainingUtf8Bytes, bool materializedOnly)
        {
            if (depth > MAX_DEPTH) return false;
            switch (value)
            {
                case null:
                    return TryAppend(builder, "null", ref remainingUtf8Bytes);
                case string s:
                    return TryWriteString(builder, s, ref remainingUtf8Bytes);
                case bool b:
                    return TryAppend(builder, b ? "true" : "false", ref remainingUtf8Bytes);
                case int i:
                    return TryAppend(builder, i.ToString(CultureInfo.InvariantCulture), ref remainingUtf8Bytes);
                case long l:
                    return TryAppend(builder, l.ToString(CultureInfo.InvariantCulture), ref remainingUtf8Bytes);
                case float f:
                    return TryWriteFloatingPoint(
                        builder, f.ToString("R", CultureInfo.InvariantCulture),
                        float.IsNaN(f) || float.IsInfinity(f), ref remainingUtf8Bytes);
                case double d:
                    return TryWriteFloatingPoint(
                        builder, d.ToString("R", CultureInfo.InvariantCulture),
                        double.IsNaN(d) || double.IsInfinity(d), ref remainingUtf8Bytes);
                case IDictionary<string, object> map:
                {
                    if (!TryAppend(builder, '{', ref remainingUtf8Bytes)) return false;
                    bool first = true;
                    foreach (KeyValuePair<string, object> entry in map)
                    {
                        if (entry.Key == null) continue;
                        if (--remainingItems < 0) return false;
                        if (!first && !TryAppend(builder, ',', ref remainingUtf8Bytes)) return false;
                        first = false;
                        if (!TryWriteString(builder, entry.Key, ref remainingUtf8Bytes)) return false;
                        if (!TryAppend(builder, ':', ref remainingUtf8Bytes)) return false;
                        if (!TryWriteValue(
                            builder, entry.Value, depth + 1, ref remainingItems,
                            ref remainingUtf8Bytes, materializedOnly))
                        {
                            return false;
                        }
                    }
                    return TryAppend(builder, '}', ref remainingUtf8Bytes);
                }
                case IDictionary legacyMap:
                {
                    if (!TryAppend(builder, '{', ref remainingUtf8Bytes)) return false;
                    bool first = true;
                    foreach (DictionaryEntry entry in legacyMap)
                    {
                        if (entry.Key == null) continue;
                        if (--remainingItems < 0) return false;
                        if (!first && !TryAppend(builder, ',', ref remainingUtf8Bytes)) return false;
                        first = false;
                        if (!TryWriteString(
                            builder, Convert.ToString(entry.Key, CultureInfo.InvariantCulture),
                            ref remainingUtf8Bytes))
                        {
                            return false;
                        }
                        if (!TryAppend(builder, ':', ref remainingUtf8Bytes)) return false;
                        if (!TryWriteValue(
                            builder, entry.Value, depth + 1, ref remainingItems,
                            ref remainingUtf8Bytes, materializedOnly))
                        {
                            return false;
                        }
                    }
                    return TryAppend(builder, '}', ref remainingUtf8Bytes);
                }
                case IEnumerable sequence:
                {
                    // A lazy sequence's first MoveNext() can block/hang and cannot be safely interrupted
                    // on the caller's thread — only materialized, Count-bearing collections are traversed.
                    if (materializedOnly && !IsMaterializedCollection(value)) return false;
                    if (!TryAppend(builder, '[', ref remainingUtf8Bytes)) return false;
                    bool first = true;
                    foreach (object item in sequence)
                    {
                        if (--remainingItems < 0) return false;
                        if (!first && !TryAppend(builder, ',', ref remainingUtf8Bytes)) return false;
                        first = false;
                        if (!TryWriteValue(
                            builder, item, depth + 1, ref remainingItems,
                            ref remainingUtf8Bytes, materializedOnly))
                        {
                            return false;
                        }
                    }
                    return TryAppend(builder, ']', ref remainingUtf8Bytes);
                }
                default:
                    return TryWriteString(
                        builder, Convert.ToString(value, CultureInfo.InvariantCulture), ref remainingUtf8Bytes);
            }
        }

        // NaN/Infinity are not valid JSON numbers — they ride as strings (a documented degrade).
        private static bool TryWriteFloatingPoint(
            StringBuilder builder, string formatted, bool nonFinite, ref int remainingUtf8Bytes)
        {
            return nonFinite
                ? TryWriteString(builder, formatted, ref remainingUtf8Bytes)
                : TryAppend(builder, formatted, ref remainingUtf8Bytes);
        }

        private static bool TryAppend(StringBuilder builder, char value, ref int remainingUtf8Bytes)
        {
            if (remainingUtf8Bytes < 1)
            {
                return false;
            }
            remainingUtf8Bytes--;
            builder.Append(value);
            return true;
        }

        private static bool TryAppend(StringBuilder builder, string value, ref int remainingUtf8Bytes)
        {
            int utf8Bytes = Encoding.UTF8.GetByteCount(value);
            if (utf8Bytes > remainingUtf8Bytes)
            {
                return false;
            }
            remainingUtf8Bytes -= utf8Bytes;
            builder.Append(value);
            return true;
        }

        private static bool TryWriteString(StringBuilder builder, string value, ref int remainingUtf8Bytes)
        {
            if (value == null) return false;

            long escapedUtf8Bytes = 2L + Encoding.UTF8.GetByteCount(value); // quotes
            foreach (char character in value)
            {
                switch (character)
                {
                    case '"':
                    case '\\':
                    case '\b':
                    case '\f':
                    case '\n':
                    case '\r':
                    case '\t':
                        escapedUtf8Bytes += 1; // one-byte source becomes a two-byte escape
                        break;
                    default:
                        if (character < 0x20)
                        {
                            escapedUtf8Bytes += 5; // one-byte source becomes "\\uXXXX"
                        }
                        break;
                }
                if (escapedUtf8Bytes > remainingUtf8Bytes) return false;
            }
            if (escapedUtf8Bytes > remainingUtf8Bytes) return false;

            remainingUtf8Bytes -= (int)escapedUtf8Bytes;
            WriteString(builder, value);
            return true;
        }

        private static void WriteString(StringBuilder builder, string value)
        {
            builder.Append('"');
            foreach (char character in value)
            {
                switch (character)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\b': builder.Append("\\b"); break;
                    case '\f': builder.Append("\\f"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    default:
                        if (character < 0x20)
                        {
                            builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            builder.Append(character);
                        }
                        break;
                }
            }
            builder.Append('"');
        }

        private static bool TryParseValue(string json, ref int position, int depth, out object value)
        {
            value = null;
            if (depth > MAX_DEPTH) return false;
            SkipWhitespace(json, ref position);
            if (position >= json.Length) return false;
            switch (json[position])
            {
                case '{': return TryParseObject(json, ref position, depth, out value);
                case '[': return TryParseArray(json, ref position, depth, out value);
                case '"':
                    if (!TryParseString(json, ref position, out string text)) return false;
                    value = text;
                    return true;
                case 't':
                    if (!TryConsumeLiteral(json, ref position, "true")) return false;
                    value = true;
                    return true;
                case 'f':
                    if (!TryConsumeLiteral(json, ref position, "false")) return false;
                    value = false;
                    return true;
                case 'n':
                    if (!TryConsumeLiteral(json, ref position, "null")) return false;
                    value = null;
                    return true;
                default:
                    return TryParseNumber(json, ref position, out value);
            }
        }

        private static bool TryParseObject(string json, ref int position, int depth, out object value)
        {
            value = null;
            Dictionary<string, object> map = new Dictionary<string, object>();
            position++; // consume '{'
            SkipWhitespace(json, ref position);
            if (position < json.Length && json[position] == '}')
            {
                position++;
                value = map;
                return true;
            }
            while (position < json.Length)
            {
                SkipWhitespace(json, ref position);
                if (position >= json.Length || json[position] != '"') return false;
                if (!TryParseString(json, ref position, out string key)) return false;
                SkipWhitespace(json, ref position);
                if (position >= json.Length || json[position] != ':') return false;
                position++; // consume ':'
                if (!TryParseValue(json, ref position, depth + 1, out object entryValue)) return false;
                map[key] = entryValue;
                SkipWhitespace(json, ref position);
                if (position >= json.Length) return false;
                if (json[position] == ',')
                {
                    position++;
                    continue;
                }
                if (json[position] == '}')
                {
                    position++;
                    value = map;
                    return true;
                }
                return false;
            }
            return false;
        }

        private static bool TryParseArray(string json, ref int position, int depth, out object value)
        {
            value = null;
            List<object> items = new List<object>();
            position++; // consume '['
            SkipWhitespace(json, ref position);
            if (position < json.Length && json[position] == ']')
            {
                position++;
                value = items;
                return true;
            }
            while (position < json.Length)
            {
                if (!TryParseValue(json, ref position, depth + 1, out object item)) return false;
                items.Add(item);
                SkipWhitespace(json, ref position);
                if (position >= json.Length) return false;
                if (json[position] == ',')
                {
                    position++;
                    continue;
                }
                if (json[position] == ']')
                {
                    position++;
                    value = items;
                    return true;
                }
                return false;
            }
            return false;
        }

        private static bool TryConsumeLiteral(string json, ref int position, string literal)
        {
            if (position + literal.Length > json.Length) return false;
            if (string.CompareOrdinal(json, position, literal, 0, literal.Length) != 0) return false;
            position += literal.Length;
            return true;
        }

        private static bool TryParseString(string json, ref int position, out string value)
        {
            value = null;
            StringBuilder builder = new StringBuilder();
            position++; // consume opening '"'
            while (position < json.Length)
            {
                char character = json[position];
                if (character == '"')
                {
                    position++;
                    value = builder.ToString();
                    return true;
                }
                if (character == '\\')
                {
                    position++;
                    if (position >= json.Length) return false;
                    char escaped = json[position];
                    switch (escaped)
                    {
                        case '"': builder.Append('"'); break;
                        case '\\': builder.Append('\\'); break;
                        case '/': builder.Append('/'); break;
                        case 'b': builder.Append('\b'); break;
                        case 'f': builder.Append('\f'); break;
                        case 'n': builder.Append('\n'); break;
                        case 'r': builder.Append('\r'); break;
                        case 't': builder.Append('\t'); break;
                        case 'u':
                            if (position + 4 >= json.Length) return false;
                            string hex = json.Substring(position + 1, 4);
                            if (!ushort.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort code)) return false;
                            builder.Append((char)code);
                            position += 4;
                            break;
                        default: return false;
                    }
                    position++;
                    continue;
                }
                builder.Append(character);
                position++;
            }
            return false; // unterminated string
        }

        private static bool TryParseNumber(string json, ref int position, out object value)
        {
            value = null;
            int start = position;
            while (position < json.Length && IsNumberCharacter(json[position]))
            {
                position++;
            }
            if (position == start) return false;
            string token = json.Substring(start, position - start);
            bool isFloatingPoint = token.IndexOf('.') >= 0 || token.IndexOf('e') >= 0 || token.IndexOf('E') >= 0;
            if (!isFloatingPoint && long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out long integral))
            {
                // Small integrals come back as int so a round-tripped int compares equal to the original.
                value = integral >= int.MinValue && integral <= int.MaxValue ? (object)(int)integral : integral;
                return true;
            }
            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double floating))
            {
                value = floating;
                return true;
            }
            return false;
        }

        private static bool IsNumberCharacter(char character)
            => (character >= '0' && character <= '9')
               || character == '-' || character == '+' || character == '.' || character == 'e' || character == 'E';

        private static void SkipWhitespace(string json, ref int position)
        {
            while (position < json.Length && char.IsWhiteSpace(json[position]))
            {
                position++;
            }
        }
    }
}
