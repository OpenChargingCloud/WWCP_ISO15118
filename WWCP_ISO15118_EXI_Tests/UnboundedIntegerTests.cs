/*
 * Copyright (c) 2021-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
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

using cloud.charging.open.protocols.ISO15118_2.Generated;

using NUnit.Framework;

namespace cloud.charging.open.protocols.ISO15118.EXI.Tests
{

    /// <summary>
    /// <c>xs:integer</c> has no largest value. Its one use in ISO 15118 is the serial number of a
    /// certificate, for which RFC 5280 allows 20 octets, and a car that lists its V2G roots lists numbers
    /// no <c>long</c> can hold.
    /// </summary>
    [TestFixture]
    public class UnboundedIntegerTests
    {

        private static Byte[] Written(BigInteger Value)
        {
            var buffer = new Byte[128];
            var writer = new BitWriter(buffer);
            ExiPrimitives.WriteInteger(ref writer, Value);
            return buffer[..writer.BytesWritten];
        }

        private static BigInteger Read(Byte[] Bytes)
        {
            var reader = new BitReader(Bytes);
            return ExiPrimitives.ReadInteger(ref reader);
        }

        [TestCase(0L)]
        [TestCase(1L)]
        [TestCase(-1L)]
        [TestCase(127L)]
        [TestCase(128L)]
        [TestCase(12345L)]
        [TestCase(-12345L)]
        [TestCase(Int64.MaxValue)]
        [TestCase(Int64.MinValue)]
        public void Whatever_fits_into_64_bits_has_the_bits_it_always_had(Int64 Value)
        {

            var buffer  = new Byte[128];
            var writer  = new BitWriter(buffer);
            ExiPrimitives.WriteSignedInteger(ref writer, Value);
            var before  = buffer[..writer.BytesWritten];

            Assert.Multiple(() => {
                Assert.That(Written(Value),        Is.EqualTo(before));
                Assert.That(Read(Written(Value)),  Is.EqualTo(new BigInteger(Value)));
            });

        }

        [TestCase("170141183460469231731687303715884105728")]
        [TestCase("-170141183460469231731687303715884105728")]
        [TestCase("1461501637330902918203684832716283019655932542975")]
        public void Whatever_does_not_is_read_back_as_it_was(String Value)
        {
            Assert.That(Read(Written(BigInteger.Parse(Value))), Is.EqualTo(BigInteger.Parse(Value)));
        }

        [Test]
        public void An_integer_that_does_not_end_is_not_read_to_its_end()
        {
            Assert.That(() => Read([ .. Enumerable.Repeat((Byte) 0xFF, 4096) ]),
                        Throws.InstanceOf<InvalidDataException>());
        }

        [Test]
        public void A_root_with_a_serial_number_of_20_octets_survives_both_EXI_and_JSON()
        {

            var serial   = new BigInteger(Convert.FromHexString("7F0102030405060708090A0B0C0D0E0F10111213"),
                                          isUnsigned: true, isBigEndian: true);

            var request  = new V2G_Message(
                               new MessageHeaderType(new Byte[8], Notification: null, Signature: null),
                               new BodyType(new CertificateInstallationReqType(
                                                "ID1",
                                                [ 0x30, 0x00 ],
                                                new ListOfRootCertificateIDsType([ new X509IssuerSerialType("CN=V2G Root CA", serial) ])
                                            ))
                           );

            var buffer   = new Byte[512];

            Assert.That(request.TryEncode(buffer, out var length),  Is.True);

            var decoded  = (V2G_Message) Iso2Codec.DecodeAny(buffer.AsSpan(0, length), out _);
            var viaJSON  = (V2G_Message) Iso2CodecJson.ParseJSON(System.Text.Json.Nodes.JsonNode.Parse(Iso2CodecJson.ToJSON(request).ToJsonString())!, "message");

            static BigInteger SerialOf(V2G_Message Message)
                => ((CertificateInstallationReqType) Message.Body.BodyElement!).ListOfRootCertificateIDs.RootCertificateID[0].X509SerialNumber;

            Assert.Multiple(() => {
                Assert.That(SerialOf(decoded),  Is.EqualTo(serial));
                Assert.That(SerialOf(viaJSON),  Is.EqualTo(serial));
            });

        }

    }

}
