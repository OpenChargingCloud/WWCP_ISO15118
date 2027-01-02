/*
 * Copyright (c) 2021-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of WWCP ISO/IEC 15118 <https://github.com/OpenChargingCloud/WWCP_ISO15118>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using Org.BouncyCastle.Asn1.Sec;
using Org.BouncyCastle.Math;

using cloud.charging.open.protocols.ISO15118_20.CommonMessages.Generated;

namespace cloud.charging.open.protocols.ISO15118.StateMachines.Iso20
{
    /// <summary>
    /// The ISO 15118-20 contract-provisioning key transport (<c>SignedInstallationData</c>): the SECC
    /// generates an <b>ephemeral secp521r1</b> key pair, runs ECDH against the EV's static OEM-provisioning
    /// public key, derives an AES-256 key, and AES-GCM-encrypts the freshly issued contract certificate's
    /// raw private scalar. The EV runs the same ECDH with its OEM private key + the transmitted
    /// <c>DHPublicKey</c> and unwraps the key. Wire shapes come from the schema:
    /// <c>DHPublicKey</c> = 133 B (uncompressed P-521 point <c>0x04‖X66‖Y66</c>),
    /// <c>SECP521_EncryptedPrivateKey</c> = 94 B (<c>IV12‖ciphertext66‖tag16</c>).
    /// <para>
    /// <b>Two things the wire does not show and both ends have to agree on.</b> The key derivation ends
    /// with three octets of other info, <c>01 55 56</c>, as in ISO 15118-2 ([V2G20-2535]). And GCM
    /// authenticates, besides the key, for whom it is and what it belongs to: the PCID the car asked with
    /// and the subject key identifier of the contract certificate ([V2G20-2492]) — see
    /// <see cref="AdditionalData"/>. Until 2026-12-28 neither was here, and nothing noticed, because both
    /// ends were ours.
    /// </para>
    /// <para>
    /// <b>Honesty note:</b> no other stack known to us implements -20 provisioning to diff against (Josev
    /// raises <c>NotImplementedError</c> on both sides). What the tests compare with was calculated with
    /// other software, but from the same reading of the standard.
    /// </para>
    /// </summary>
    public static class ContractProvisioning
    {
        private const int ScalarBytes = 66;   // secp521r1
        private const int IvBytes     = 12;
        private const int TagBytes    = 16;

        /// <summary>Encrypts <paramref name="contractKey"/>'s raw private scalar for the holder of
        /// <paramref name="oemPublicKey"/> (a P-521 OEM-provisioning key): ephemeral ECDH → AES-256-GCM.
        /// Returns the wire fields of <c>SignedInstallationData</c>.</summary>
        /// <param name="oemPublicKey">The key of the car's OEM provisioning certificate.</param>
        /// <param name="contractKey">The contract's private key.</param>
        /// <param name="pcid">The PCID of the car, which is the common name of its OEM provisioning certificate.</param>
        /// <param name="contractCertificate">The contract certificate the key belongs to.</param>
        public static (byte[] DhPublicKey, byte[] EncryptedPrivateKey) EncryptContractKey(
            ECDiffieHellmanPublicKey oemPublicKey, ECDsa contractKey, string pcid, X509Certificate2 contractCertificate)
        {
            using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP521);
            var aesKey = DeriveKey(ephemeral.DeriveRawSecretAgreement(oemPublicKey));

            var scalar = FixedWidthScalar(contractKey);
            var iv = RandomNumberGenerator.GetBytes(IvBytes);
            var output = new byte[IvBytes + ScalarBytes + TagBytes];
            iv.CopyTo(output, 0);
            using (var gcm = new AesGcm(aesKey, TagBytes))
                gcm.Encrypt(iv, scalar, output.AsSpan(IvBytes, ScalarBytes), output.AsSpan(IvBytes + ScalarBytes, TagBytes),
                            AdditionalData(pcid, contractCertificate));

            return (UncompressedPoint(ephemeral), output);
        }

        /// <summary>The EV side: repeats the ECDH with its OEM-provisioning private key and the SECC's
        /// <paramref name="dhPublicKey"/>, unwraps the scalar, and reconstructs the contract private key.
        /// Throws <see cref="CryptographicException"/> if the GCM tag does not authenticate — which is also
        /// what happens when the key was meant for another car or belongs to another contract.</summary>
        public static ECDsa RecoverContractKey(ECDiffieHellman oemKey, byte[] dhPublicKey, byte[] encryptedPrivateKey,
                                               string pcid, X509Certificate2 contractCertificate)
        {
            if (dhPublicKey.Length != 1 + 2 * ScalarBytes || dhPublicKey[0] != 0x04)
                throw new CryptographicException($"DHPublicKey: expected a {1 + 2 * ScalarBytes}-byte uncompressed P-521 point.");
            if (encryptedPrivateKey.Length != IvBytes + ScalarBytes + TagBytes)
                throw new CryptographicException($"SECP521_EncryptedPrivateKey: expected {IvBytes + ScalarBytes + TagBytes} bytes.");

            using var ephemeralPub = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP521,
                Q = new ECPoint
                {
                    X = dhPublicKey[1..(1 + ScalarBytes)],
                    Y = dhPublicKey[(1 + ScalarBytes)..],
                },
            });
            var aesKey = DeriveKey(oemKey.DeriveRawSecretAgreement(ephemeralPub.PublicKey));

            var scalar = new byte[ScalarBytes];
            using (var gcm = new AesGcm(aesKey, TagBytes))
                gcm.Decrypt(encryptedPrivateKey.AsSpan(0, IvBytes),
                            encryptedPrivateKey.AsSpan(IvBytes, ScalarBytes),
                            encryptedPrivateKey.AsSpan(IvBytes + ScalarBytes, TagBytes),
                            scalar,
                            AdditionalData(pcid, contractCertificate));

            // .NET cannot import an EC private key without its public point — derive Q = d·G via BouncyCastle.
            var domain = SecNamedCurves.GetByName("secp521r1");
            var q = domain.G.Multiply(new BigInteger(1, scalar)).Normalize();
            var ecdsa = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP521,
                D = scalar,
                Q = new ECPoint
                {
                    X = q.AffineXCoord.GetEncoded(),
                    Y = q.AffineYCoord.GetEncoded(),
                },
            });
            return ecdsa;
        }

        /// <summary>What the GCM tag covers besides the key ([V2G20-2492]): the PCID in capital letters and
        /// digits without separators, followed by the contract certificate's subject key identifier in
        /// upper-case hex.</summary>
        /// <remarks>The identifier is taken from the certificate, because that is the one thing both ends
        /// have. [V2G20-1852] wants it to be method 2 of RFC 5280 §4.2.1.2, eight octets, and it is
        /// calculated that way for a certificate without the extension.</remarks>
        public static byte[] AdditionalData(string pcid, X509Certificate2 contractCertificate)
        {

            var identifier = contractCertificate.Extensions.OfType<X509SubjectKeyIdentifierExtension>().FirstOrDefault()
                          ?? new X509SubjectKeyIdentifierExtension(contractCertificate.PublicKey,
                                                                   X509SubjectKeyIdentifierHashAlgorithm.ShortSha1,
                                                                   critical: false);

            return Encoding.ASCII.GetBytes(
                       string.Concat(pcid.Where(char.IsAsciiLetterOrDigit)).ToUpperInvariant() +
                       Convert.ToHexString(identifier.SubjectKeyIdentifierBytes.Span)
                   );

        }

        /// <summary>The PCID of a car: the common name of its OEM provisioning certificate.</summary>
        public static string PcidOf(X509Certificate2 oemCertificate)
            => oemCertificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);

        /// <summary>The concatenation KDF of NIST SP 800-56A §5.8.1 with SHA-512: <c>SHA-512(counter=1 ‖ Z ‖
        /// 01 55 56)</c>, truncated to the 32-byte AES-256 key. The other info is the algorithm identifier
        /// and one letter for each party, U and V ([V2G20-2535]).</summary>
        private static byte[] DeriveKey(byte[] z)
            => SHA512.HashData([ 0, 0, 0, 1, .. z, 0x01, 0x55, 0x56 ])[..32];

        private static byte[] FixedWidthScalar(ECDsa key)
        {
            var d = key.ExportParameters(includePrivateParameters: true).D
                ?? throw new CryptographicException("contract key has no private scalar.");
            if (d.Length == ScalarBytes) return d;
            var padded = new byte[ScalarBytes];                 // left-pad to the fixed 66-byte width
            d.CopyTo(padded, ScalarBytes - d.Length);
            return padded;
        }

        private static byte[] UncompressedPoint(ECDiffieHellman key)
        {
            var p = key.ExportParameters(includePrivateParameters: false).Q;
            var point = new byte[1 + 2 * ScalarBytes];
            point[0] = 0x04;
            Pad(p.X!).CopyTo(point, 1);
            Pad(p.Y!).CopyTo(point, 1 + ScalarBytes);
            return point;

            static byte[] Pad(byte[] c)
            {
                if (c.Length == ScalarBytes) return c;
                var padded = new byte[ScalarBytes];
                c.CopyTo(padded, ScalarBytes - c.Length);
                return padded;
            }
        }
    }
}
