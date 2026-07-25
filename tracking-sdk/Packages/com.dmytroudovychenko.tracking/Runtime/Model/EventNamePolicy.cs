using System.Text;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// The single protocol-wide contract for event names: trim, non-empty, UTF-8 byte cap.
    /// Mirrored verbatim by the receiver (<c>track.php</c>) so client and server agree on validity.
    /// </summary>
    /// <remarks>
    /// The trimmed form is canonical (what gets stored and sent). Names are case-sensitive with no
    /// character-set restriction beyond non-whitespace and the byte cap. Length is measured in UTF-8
    /// bytes, not chars, so a short-looking multi-byte name can still exceed the cap.
    /// </remarks>
    internal static class EventNamePolicy
    {
        /// <summary>Protocol-wide cap on the trimmed event name, in UTF-8 bytes. The wire contract —
        /// a host may tighten it via <see cref="TrackingConfig.MaxEventNameUtf8Bytes"/>, never exceed it.</summary>
        public const int MAX_UTF8_BYTE_COUNT = 128;

        /// <summary>Trims the name and validates it against <paramref name="maxUtf8Bytes"/> (the effective
        /// cap the caller resolved). <c>false</c> — null, whitespace-only, or over the byte cap — means reject.</summary>
        public static bool TryNormalize(string name, int maxUtf8Bytes, out string normalized)
        {
            normalized = null;
            if (name == null)
            {
                return false;
            }
            string trimmed = name.Trim();
            if (trimmed.Length == 0)
            {
                return false;
            }
            if (Encoding.UTF8.GetByteCount(trimmed) > maxUtf8Bytes)
            {
                return false;
            }
            normalized = trimmed;
            return true;
        }
    }
}
