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

using System.Security.Cryptography;

using cloud.charging.open.protocols.ISO15118_2.Generated;

using NUnit.Framework;

namespace cloud.charging.open.protocols.ISO15118.EXI.Tests
{

    /// <summary>
    /// The fragment of an element whose name is declared with more than one type. In ISO 15118-2 that is
    /// <c>eMAID</c>, which every contract a provisioning service issues is signed over.
    /// </summary>
    /// <remarks>
    /// Compared with digests out of signatures of Hubject's provisioning service, as printed in the
    /// examples of its Open Plug&amp;Charge Protocol 1.0.0 (<c>reference/cps.v1.json</c> and
    /// <c>reference/ccp.v1.json</c>). cbV2G is no help here: it digests this element with the grammar of
    /// its complex type, as did we, and arrives at another value.
    /// </remarks>
    [TestFixture]
    public class ElementFragmentGrammarTests
    {

        private static Byte[] FragmentOf(EMAIDType EMAID)
        {
            var buffer = new Byte[512];
            Assert.That(Iso2Codec.EncodeFragment_eMAID(EMAID, buffer, out var length), Is.True);
            return buffer[..length];
        }

        [TestCase("EMP99CQATEST001", "00638ebb0eb4ec11d1fcc68aa70000b28cd703311e25ba40921645718f9039dd")]
        [TestCase("EMP99CQAPAB004",  "516c9d1eb395c6d06101a21b8566804529aefefad96f5cf6ec8fe8be4226bd09")]
        public void An_eMAID_is_digested_as_Hubject_does_it(String EMAID, String Digest)
        {
            Assert.That(Convert.ToHexStringLower(SHA256.HashData(FragmentOf(new EMAIDType("ID4", EMAID)))),
                        Is.EqualTo(Digest));
        }

        [Test]
        public void And_can_be_read_again()
        {

            var fragment = FragmentOf(new EMAIDType("ID4", "EMP99CQATEST001"));

            Assert.Multiple(() => {

                Assert.That(Iso2Codec.DecodeFragment_eMAID(fragment, out _),
                            Is.EqualTo(new EMAIDType("ID4", "EMP99CQATEST001")));

                // The second event code, turned into that of an attribute an eMAID does not have.
                fragment[1] ^= 0x01;
                Assert.That(() => Iso2Codec.DecodeFragment_eMAID(fragment, out _), Throws.Exception);

            });

        }

        /// <summary>
        /// Only a name with several types gets the other grammar. All other fragments are compared with
        /// cbV2G elsewhere and must stay as they are.
        /// </summary>
        [Test]
        public void An_element_with_one_type_keeps_the_grammar_of_that_type()
        {

            static String SchemaWith(String AnotherType) => $"""
                <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns="urn:test:f" targetNamespace="urn:test:f"
                           elementFormDefault="qualified" attributeFormDefault="qualified">
                  <xs:element name="Signed" type="SignedType"/>
                  <xs:complexType name="SignedType">
                    <xs:simpleContent>
                      <xs:extension base="xs:string"><xs:attribute name="Id" type="xs:ID" use="required"/></xs:extension>
                    </xs:simpleContent>
                  </xs:complexType>
                  <xs:element name="Other" type="OtherType"/>
                  <xs:complexType name="OtherType">
                    <xs:sequence><xs:element name="Signed" type="{AnotherType}"/></xs:sequence>
                  </xs:complexType>
                </xs:schema>
                """;

            var one = Infrastructure.GeneratorHarness.Run([ "Signed" ], ("f.xsd", SchemaWith("SignedType")));
            var two = Infrastructure.GeneratorHarness.Run([ "Signed" ], ("f.xsd", SchemaWith("xs:string")));

            Assert.Multiple(() => {

                Assert.That(one.Diagnostics,      Is.Empty);
                Assert.That(two.Diagnostics,      Is.Empty);

                Assert.That(one.GeneratedSource,  Does.Not.Contain("element fragment grammar"));

                // AT(Id) AT(*) SE(Other) SE(Signed) SE(*) EE CH: seven, and one for everything else.
                Assert.That(two.GeneratedSource,  Does.Contain("w.WriteBits(0, 3);   // AT(Id), element fragment grammar"));
                Assert.That(two.GeneratedSource,  Does.Contain("w.WriteBits(6, 3);   // CH"));

                // SE(Other) SE(Signed) SE(*) EE CH: five, and again one.
                Assert.That(two.GeneratedSource,  Does.Contain("w.WriteBits(3, 3);   // element EE"));

                Assert.That(Infrastructure.GeneratorHarness.CompileErrors(two, typeof(ExiPrimitives)),  Is.Empty);

            });

        }

    }

}
