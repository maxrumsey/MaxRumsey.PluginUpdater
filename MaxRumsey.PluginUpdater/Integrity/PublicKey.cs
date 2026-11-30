using System;
using System.Security.Cryptography;

namespace MaxRumsey.PluginUpdater.Integrity
{
    /// <summary>
    /// Imports an embedded ECDSA P-256 public key. net481 has no ImportFromPem, so the key is embedded as
    /// base64 of the raw point: X||Y (64 bytes), or 0x04||X||Y (65 bytes, uncompressed SEC1).
    /// Shared with MaxRumsey.PluginUpdater.Tool (linked source).
    /// </summary>
    internal static class PublicKey
    {
        public const int CoordinateSize = 32;

        public static ECDsa Import(string base64)
        {
            byte[] raw;
            try
            {
                raw = Convert.FromBase64String((base64 ?? "").Trim());
            }
            catch (FormatException ex)
            {
                throw new IntegrityException(IntegrityFailure.BadPublicKey, "Public key is not valid base64.", ex);
            }

            int offset;
            if (raw.Length == 2 * CoordinateSize) offset = 0;
            else if (raw.Length == 2 * CoordinateSize + 1 && raw[0] == 0x04) offset = 1;
            else throw new IntegrityException(IntegrityFailure.BadPublicKey, "Public key must be a raw P-256 point (64 bytes X||Y, or 65 bytes 0x04||X||Y).");

            var x = new byte[CoordinateSize];
            var y = new byte[CoordinateSize];
            Buffer.BlockCopy(raw, offset, x, 0, CoordinateSize);
            Buffer.BlockCopy(raw, offset + CoordinateSize, y, 0, CoordinateSize);

            var parameters = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = x, Y = y },
            };

            try
            {
                parameters.Validate();
                return ECDsa.Create(parameters); // throws if the point is not on the curve
            }
            // net481 CNG reports an off-curve point as PlatformNotSupportedException ("curve ... not valid for this platform").
            catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException)
            {
                throw new IntegrityException(IntegrityFailure.BadPublicKey, "Public key is not a valid P-256 point.", ex);
            }
        }

        /// <summary>Exports the public half of <paramref name="key"/> in the embedded X||Y base64 form.</summary>
        public static string Export(ECDsa key)
        {
            var p = key.ExportParameters(includePrivateParameters: false);
            var raw = new byte[2 * CoordinateSize];
            Buffer.BlockCopy(p.Q.X!, 0, raw, 0, CoordinateSize);
            Buffer.BlockCopy(p.Q.Y!, 0, raw, CoordinateSize, CoordinateSize);
            return Convert.ToBase64String(raw);
        }
    }
}
