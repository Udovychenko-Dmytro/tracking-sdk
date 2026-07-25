using System;
using System.Globalization;
using System.Text;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Enqueue-time whitelist: coerces an arbitrary payload value to a primitive the wire understands
    /// (string / bool / int / long / float / double) or a JSON string for materialized nested collections.
    /// <c>false</c> means the entry is dropped (the caller logs a Warning) — never garbage on the wire.
    /// </summary>
    /// <remarks>
    /// Runs on the caller's thread pre-enqueue. Coerced values are immutable, so a dictionary copy alone
    /// gives snapshot isolation. See <see cref="PayloadLimits"/> for the per-value caps; the coercion
    /// matrix is documented in DESIGN.md (payload coercion policy).
    /// </remarks>
    internal static class PayloadCoercion
    {
        /// <summary>Coerces <paramref name="value"/> to a whitelisted primitive (or JSON string).
        /// <c>false</c> — null, a lazy sequence, an over-cap value, or a throwing/null <c>ToString</c> —
        /// means drop the entry.</summary>
        public static bool TryCoerce(object value, in PayloadLimits limits, out object coerced)
        {
            coerced = null;
            switch (value)
            {
                case null:
                    return false;
                case string s:
                    coerced = s;
                    break;
                case bool b:
                    coerced = b;
                    break;
                case int i:
                    coerced = i;
                    break;
                case long l:
                    coerced = l;
                    break;
                case byte bt:
                    coerced = (int)bt;
                    break;
                case sbyte sb:
                    coerced = (int)sb;
                    break;
                case short sh:
                    coerced = (int)sh;
                    break;
                case ushort us:
                    coerced = (int)us;
                    break;
                case uint ui:
                    coerced = (long)ui;
                    break;
                case ulong ul:
                    coerced = ul <= long.MaxValue ? (object)(long)ul : ul.ToString(CultureInfo.InvariantCulture);
                    break;
                case float f:
                    coerced = f;
                    break;
                case double d:
                    coerced = d;
                    break;
                case decimal m:
                    coerced = m.ToString(CultureInfo.InvariantCulture);
                    break;
                case char c:
                    coerced = c.ToString();
                    break;
                case DateTime dt:
                    coerced = dt.ToString("O", CultureInfo.InvariantCulture);
                    break;
                case DateTimeOffset dto:
                    coerced = dto.ToString("O", CultureInfo.InvariantCulture);
                    break;
                case Enum e:
                    coerced = e.ToString();
                    break;
                default:
                    if (PayloadJson.IsNested(value))
                    {
                        // Lazy sequences are rejected outright; materialized collections → JSON string.
                        if (!PayloadJson.IsMaterializedCollection(value)) return false;
                        if (!PayloadJson.TryToJson(
                            value, limits.MaxNestedItemsPerValue, limits.MaxSerializedValueUtf8Bytes,
                            materializedOnly: true, out string json))
                        {
                            return false;
                        }
                        coerced = json;
                    }
                    else if (!TryGuardedToString(value, out string text))
                    {
                        return false;
                    }
                    else
                    {
                        coerced = text;
                    }
                    break;
            }

            // Only string/JSON values can be large; native scalars are trivially small.
            if (coerced is string result && Encoding.UTF8.GetByteCount(result) > limits.MaxSerializedValueUtf8Bytes)
            {
                coerced = null;
                return false;
            }
            return true;
        }

        private static bool TryGuardedToString(object value, out string text)
        {
            text = null;
            try
            {
                text = value is IFormattable formattable
                    ? formattable.ToString(null, CultureInfo.InvariantCulture)
                    : value.ToString();
            }
            catch (Exception)
            {
                return false;
            }
            return text != null;
        }
    }
}
