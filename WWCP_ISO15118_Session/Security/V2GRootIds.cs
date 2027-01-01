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

using System.Numerics;

using Org.BouncyCastle.Asn1.X509;

namespace cloud.charging.open.protocols.ISO15118.Security
{

    /// <summary>
    /// The V2G roots a car names when it asks for a contract: the <c>ListOfRootCertificateIDs</c> of a
    /// certificate installation or update, in -2 and in -20.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both editions want every V2G root installed in the car there (-2 §8.5.2.27, <c>[V2G20-1339]</c>), so
    /// that whoever issues the contract can answer with a chain this car is able to check. A root is named
    /// by its issuer and serial number, which for a self-signed certificate is its own name.
    /// </para>
    /// <para>
    /// The name is written as RFC 4514 has it, most specific part first and no blank after the comma:
    /// <c>CN=V2GRootCA,O=EVerest,C=DE,DC=V2G</c>. XMLDSig asks for that form, and the receiver compares text.
    /// .NET's <c>X509Certificate2.Issuer</c> puts blanks in between.
    /// </para>
    /// </remarks>
    public static class V2GRootIds
    {

        /// <summary>The most roots the schema of either edition has room for.</summary>
        public const Int32 Maximum = 20;

        /// <summary>What a car names that was told no roots. The list must not be empty, and the recorded
        /// sessions carry this name.</summary>
        public const String DevRootName = "CN=V2GRootCA (dev)";

        /// <summary>
        /// Issuer name and serial number of each root, the first <see cref="Maximum"/> of them.
        /// </summary>
        /// <param name="V2GRoots">The roots (DER). <c>null</c> or empty names <see cref="DevRootName"/>.</param>
        public static IReadOnlyList<(String IssuerName, BigInteger SerialNumber)> Of(IReadOnlyList<Byte[]>? V2GRoots)

            => V2GRoots is { Count: > 0 }
                   ? V2GRoots.Take(Maximum).Select(IdOf).ToArray()
                   : [(DevRootName, BigInteger.One)];

        private static (String, BigInteger) IdOf(Byte[] root)
        {
            var certificate = X509CertificateStructure.GetInstance(root);
            return (certificate.Issuer.ToString(true, X509Name.RFC2253Symbols),
                    new BigInteger(certificate.SerialNumber.Value.ToByteArray(), isBigEndian: true));
        }

    }

}
