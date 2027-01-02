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

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

using cloud.charging.open.protocols.ISO15118.EXI.Dispatch;
using cloud.charging.open.protocols.ISO15118.StateMachines.Iso20;
using cloud.charging.open.protocols.ISO15118.Tests.StateMachines;
using cloud.charging.open.protocols.ISO15118.Timing;
using cloud.charging.open.protocols.ISO15118_20.CommonMessages;
using cloud.charging.open.protocols.ISO15118_20.CommonMessages.Generated;

using NUnit.Framework;

namespace cloud.charging.open.protocols.ISO15118.Session.Tests.StateMachines
{

    /// <summary>
    /// ISO 15118-<b>20</b> contract provisioning: what the wrapped key authenticates, and whose signature
    /// a car accepts.
    /// </summary>
    [TestFixture]
    public class Iso20ContractProvisioningTests
    {

        #region Data

        // Wrapped with Python's 'cryptography' 51.0.1, following [V2G20-2535] and [V2G20-2492]. The
        // contract key begins with a zero byte. All of them are throwaway test keys.
        private const String PCID          = "WP0ZZZ12345678ABC9";
        private const String ContractSKI   = "49C0C64D4A7DA8D0";

        private const String VehicleKey    = "006f37c907e11d3c86b9c340d0be5b06c5310441f41ac78ff1aecb48f14182710f78f13abbf16bf1e46ad6161fda91596db1" +
                                             "9da798e8a549cf611b6c75ad7e18d039";
        private const String ContractKey   = "000071101637b08264db5102fce89d9090b2233bb57c56226b2813e7f18195ad75960cd2d06f3a6418099bce56c6158e6f2b" +
                                             "4a5e37a52e781a2edd2d11d848f3f73d";
        private const String DHPublicKey   = "04018b262eeae4ff1d81484b2bb1f257409e5c8000905c0d31a005b3cdd340b9efea34026cd7d1e272b11a70bdc601cb48ff" +
                                             "6046f540bc542ac66fc6287cb854a260380026b6f5ed45d960a2350192445c790bfc53235c7e6b03a0c36368ac489a5ad01b" +
                                             "848d277d13f71637784ba7e996fe286e2a9d650f7de5e159e058d67fab205a9b93";
        private const String EncryptedKey  = "a56871c7ca68e390c036ae4378e3df02a453ee2d6ffcd4bb43ec7e2d18a61d07f08e7114e149087caf3a8bf720914fafae7c" +
                                             "a115051f5222e7b07fe4de0e496a82b9268858eaa9b508a029c6fd14c2aae4a17c65a688ac1974e0dadebbe6";

        private static ECParameters P521(String PrivateKey)
            => new () {
                   Curve  = ECCurve.NamedCurves.nistP521,
                   D      = Convert.FromHexString(PrivateKey)
               };

        private static X509Certificate2 CertificateFor(ECDsa Key, String Subject, Boolean WithIdentifier = true)
        {

            var request = new CertificateRequest(Subject, Key, HashAlgorithmName.SHA512);

            if (WithIdentifier)
                request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(
                                                      request.PublicKey,
                                                      X509SubjectKeyIdentifierHashAlgorithm.ShortSha1,
                                                      critical: false
                                                  ));

            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));

        }

        #endregion


        #region The key transport

        [Test]
        public void A_key_somebody_else_wrapped_comes_out()
        {

            using var vehicle      = ECDiffieHellman.Create(P521(VehicleKey));
            using var contract     = ECDsa.          Create(P521(ContractKey));
            using var certificate  = CertificateFor(contract, "CN=DEABCC123456789");

            using var recovered    = ContractProvisioning.RecoverContractKey(vehicle,
                                                                             Convert.FromHexString(DHPublicKey),
                                                                             Convert.FromHexString(EncryptedKey),
                                                                             PCID,
                                                                             certificate);

            Assert.That(Convert.ToHexStringLower(recovered.ExportParameters(true).D!), Is.EqualTo(ContractKey));

        }

        /// <summary>
        /// The PCID as people write it and as it is calculated with are not the same text, and a contract
        /// certificate need not say what its identifier is.
        /// </summary>
        [TestCase("WP0ZZZ12345678ABC9",     true)]
        [TestCase("WP0-ZZZ-12345678ABC-9",  true)]
        [TestCase("wp0zzz12345678abc9",     false)]
        public void What_is_authenticated_is_the_PCID_and_the_identifier_of_the_contract(String AsWritten, Boolean WithIdentifier)
        {

            using var contract     = ECDsa.Create(P521(ContractKey));
            using var certificate  = CertificateFor(contract, "CN=DEABCC123456789", WithIdentifier);

            Assert.That(Encoding.ASCII.GetString(ContractProvisioning.AdditionalData(AsWritten, certificate)),
                        Is.EqualTo(PCID + ContractSKI));

        }

        [Test]
        public void A_key_for_another_car_or_of_another_contract_is_refused()
        {

            using var vehicle      = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP521);
            using var contract     = ECDsa.          Create(ECCurve.NamedCurves.nistP521);
            using var another      = ECDsa.          Create(ECCurve.NamedCurves.nistP521);
            using var certificate  = CertificateFor(contract, "CN=DEABCC123456789");
            using var other        = CertificateFor(another,  "CN=DEABCC123456789");

            var (dhPublicKey, wrapped) = ContractProvisioning.EncryptContractKey(vehicle.PublicKey, contract, PCID, certificate);

            using var recovered    = ContractProvisioning.RecoverContractKey(vehicle, dhPublicKey, wrapped, PCID, certificate);

            Assert.Multiple(() => {

                Assert.That(recovered.ExportParameters(true).D,  Is.EqualTo(contract.ExportParameters(true).D));

                Assert.That(() => ContractProvisioning.RecoverContractKey(vehicle, dhPublicKey, wrapped, "WP0ZZZ12345678ABD8", certificate),
                            Throws.InstanceOf<CryptographicException>(),
                            "another car");

                Assert.That(() => ContractProvisioning.RecoverContractKey(vehicle, dhPublicKey, wrapped, PCID, other),
                            Throws.InstanceOf<CryptographicException>(),
                            "another contract");

            });

        }

        #endregion

        #region The exchange

        /// <summary>
        /// A whole session of a car that has nothing but what its manufacturer gave it, and leaves with a
        /// contract it can use.
        /// </summary>
        [Test]
        public async Task A_car_without_a_contract_leaves_with_one()
        {

            using var vehicleKey   = ECDsa.Create(ECCurve.NamedCurves.nistP521);
            using var agreement    = ECDiffieHellman.Create(vehicleKey.ExportParameters(true));

            var request            = new CertificateRequest("CN=WP0-ZZZ-12345678ABC-9", vehicleKey, HashAlgorithmName.SHA512);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                                                  X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyAgreement,
                                                  critical: true
                                              ));
            using var provisioning = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));

            var (vehicleEnd, stationEnd) = InMemoryStream.Pair();
            using var timeout      = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            var station            = new Secc20Mcs(TimeSpan.FromSeconds(60), TimeProvider.System);
            var vehicle            = new Evcc20Mcs(vehicleEnd, TimeProvider.System, new NoDelay(), TimeSpan.FromSeconds(5)) {
                                         ChargeLoopMsgTimeout  = TimeSpan.FromSeconds(5),
                                         CertInstallRequest    = new CertInstallEvccOptions(provisioning.RawData, [], vehicleKey, agreement)
                                     };

            var running            = station.RunAsync(stationEnd, timeout.Token);
            await vehicle.RunAsync(timeout.Token);
            vehicleEnd.Dispose();
            await running;

            Assert.That(vehicle.InstalledContractKey,          Is.Not.Null);
            Assert.That(vehicle.InstalledContractCertificate,  Is.Not.Null);

            using var installed    = X509CertificateLoader.LoadCertificate(vehicle.InstalledContractCertificate!);
            using var publicKey    = installed.GetECDsaPublicKey()!;

            Assert.Multiple(() => {
                Assert.That(station.CertInstall?.SignatureOk,     Is.True, "the station checked the car's request");
                Assert.That(station.CertInstall?.EncryptedForOem, Is.True);
                Assert.That(vehicle.InstalledContractVerdict,     Is.EqualTo(new Iso20ContractVerdict(true, 1, true, true)));
                Assert.That(vehicle.InstalledContractKey!.ExportParameters(false).Q.X,
                            Is.EqualTo(publicKey.ExportParameters(false).Q.X));
            });

            // The car would take either encoding, so what the station signed has to be looked at itself.
            var response           = SentBy<CertificateInstallationRes>(stationEnd).Single();
            using var service      = X509CertificateLoader.LoadCertificate(response.CPSCertificateChain.Certificate);
            using var serviceKey   = service.GetECDsaPublicKey()!;

            AssertSignedAsTheStandardSays(response.Header.Signature, serviceKey);

        }

        /// <summary>
        /// What a station sent, read off the wire. The handshake is left out: its payload type is that of
        /// ISO 15118-2 as well, and only the phase of the session tells them apart.
        /// </summary>
        private static IEnumerable<T> SentBy<T>(Stream StationEnd)
        {
            foreach (var frame in ((InMemoryStream) StationEnd).Written)
            {

                if (BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(2)) == V2GTPCodec.PayloadType_AppProtocol)
                    continue;

                Assert.That(V2GTPDispatcher.TryDecode(frame, out _, out var message, out var error),  Is.True, error);

                if (message is T wanted)
                    yield return wanted;

            }
        }

        private static void AssertSignedAsTheStandardSays(SignatureType? Signature, ECDsa Key)
        {

            Assert.That(Signature,  Is.Not.Null);

            Assert.Multiple(() => {
                Assert.That(Signature!.SignedInfo.SignatureMethod.Algorithm,  Is.EqualTo(V2GSignature.EcdsaSha512));
                Assert.That(XmlDsigInteropVerify.VerifyStandaloneXmldsig(Signature.SignedInfo, Signature.SignatureValue.Value,
                                                                         Key, HashAlgorithmName.SHA512),
                            Is.True,  "with the schema of XMLDSig alone");
                Assert.That(V2GSignature.Verify(Signature.SignedInfo, Signature.SignatureValue.Value, Key),
                            Is.False, "with the schema of the messages");
            });

        }

        #endregion

        #region The price schedule

        /// <summary>
        /// A station with a tariff key signs what it offers, and the car can tell whose offer it is.
        /// </summary>
        [TestCase(true)]
        [TestCase(false)]
        public async Task A_signed_price_schedule_is_accepted_only_from_who_signed_it(Boolean TheRightKey)
        {

            using var tariffKey    = ECDsa.Create(ECCurve.NamedCurves.nistP521);
            using var anotherKey   = ECDsa.Create(ECCurve.NamedCurves.nistP521);

            var (vehicleEnd, stationEnd) = InMemoryStream.Pair();
            using var timeout      = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            var station            = new Secc20Mcs(TimeSpan.FromSeconds(60), TimeProvider.System) { TariffSignKey = tariffKey };
            var vehicle            = new Evcc20Mcs(vehicleEnd, TimeProvider.System, new NoDelay(), TimeSpan.FromSeconds(5)) {
                                         ChargeLoopMsgTimeout  = TimeSpan.FromSeconds(5),
                                         TariffVerifyKey       = TheRightKey ? tariffKey : anotherKey
                                     };

            var running            = station.RunAsync(stationEnd, timeout.Token);
            await vehicle.RunAsync(timeout.Token);
            vehicleEnd.Dispose();
            await running;

            Assert.That(vehicle.Tariff,  Is.EqualTo(new Iso20TariffResult(true, true, TheRightKey)));

            AssertSignedAsTheStandardSays(
                SentBy<ScheduleExchangeRes>(stationEnd).Last().Header.Signature,
                tariffKey
            );

        }

        /// <summary>
        /// Stations of before 2026-12-28 signed with the schema of the messages.
        /// </summary>
        [Test]
        public void A_price_schedule_an_older_station_signed_is_still_accepted()
        {

            using var tariffKey    = ECDsa.Create(ECCurve.NamedCurves.nistP521);
            using var anotherKey   = ECDsa.Create(ECCurve.NamedCurves.nistP521);

            var schedule           = new AbsolutePriceScheduleType(
                                         Id:                          "price1",
                                         TimeAnchor:                  0,
                                         PriceScheduleID:             1,
                                         PriceScheduleDescription:    null,
                                         Currency:                    "EUR",
                                         Language:                    "en",
                                         PriceAlgorithm:              "urn:iso:std:iso:15118:-20:PriceAlgorithm:1-Power",
                                         MinimumCost:                 null,
                                         MaximumCost:                 null,
                                         TaxRules:                    null,
                                         PriceRuleStacks:             new PriceRuleStackListType([
                                                                          new PriceRuleStackType(3600, [
                                                                              new PriceRuleType(new RationalNumberType(-2, 25), null, null, null, null,
                                                                                                new RationalNumberType(3, 0))
                                                                          ])
                                                                      ]),
                                         OverstayRules:               null,
                                         AdditionalSelectedServices:  null
                                     );

            var buffer             = new Byte[4096];
            Assert.That(CommonMessagesCodec.EncodeFragment_AbsolutePriceSchedule(schedule, buffer, out var length),  Is.True);

            var signedInfo         = V2GSignature.BuildSignedInfo("price1", V2GSignature.Digest(buffer.AsSpan(0, length)), includeExiTransform: true);
            var signature          = V2GSignature.BuildSignature(signedInfo, V2GSignature.Sign(signedInfo, tariffKey));

            var response           = new ScheduleExchangeRes(
                                         new MessageHeaderType(SessionID: new Byte[8], TimeStamp: 1_700_000_000UL, Signature: signature),
                                         ResponseCode.OK,
                                         Processing.Finished,
                                         GoToPause:                   false,
                                         Dynamic_SEResControlMode:    new Dynamic_SEResControlModeType(null, null, null, schedule, null),
                                         Scheduled_SEResControlMode:  null
                                     );

            Assert.Multiple(() => {
                Assert.That(Iso20PriceScheduleCheck.Evaluate(response, signature, tariffKey),   Is.EqualTo(new Iso20TariffResult(true, true, true)));
                Assert.That(Iso20PriceScheduleCheck.Evaluate(response, signature, anotherKey),  Is.EqualTo(new Iso20TariffResult(true, true, false)));
            });

        }

        #endregion

        #region The signature of the provisioning service

        /// <summary>
        /// [V2G20-1449] has the SignedInfo encoded with the schema of XMLDSig alone. Our own station did it
        /// with that of the message set for a while. A car has to live with both, and with nothing else.
        /// </summary>
        [Test]
        public void A_car_accepts_a_signature_in_either_grammar_and_no_forged_one()
        {

            using var contractKey  = ECDsa.Create(ECCurve.NamedCurves.nistP521);
            using var contract     = CertificateFor(contractKey, "CN=DEABCC123456789");
            using var serviceKey   = ECDsa.Create(ECCurve.NamedCurves.nistP521);
            using var service      = CertificateFor(serviceKey,  "CN=Provisioning service, DC=CPS");

            var data = new SignedInstallationDataType(
                           "sid1",
                           new ContractCertificateChainType(contract.RawData, new SubCertificatesType([ service.RawData ])),
                           EcdhCurve.SECP521,
                           Convert.FromHexString(DHPublicKey),
                           SECP521_EncryptedPrivateKey:  Convert.FromHexString(EncryptedKey),
                           X448_EncryptedPrivateKey:     null,
                           TPM_EncryptedPrivateKey:      null
                       );

            var buffer      = new Byte[8192];
            Assert.That(CommonMessagesCodec.EncodeFragment_SignedInstallationData(data, buffer, out var length),  Is.True);

            var signedInfo  = V2GSignature.BuildSignedInfo("sid1", V2GSignature.Digest(buffer.AsSpan(0, length)), includeExiTransform: true);
            var combined    = V2GSignature.BuildSignature(signedInfo, V2GSignature.Sign(signedInfo, serviceKey));
            var standalone  = XmlDsigInteropSign.Sign("sid1", buffer.AsSpan(0, length), serviceKey, XmlDsigSuite.Iso20);
            var forged      = XmlDsigInteropSign.Sign("sid1", buffer.AsSpan(0, length), contractKey, XmlDsigSuite.Iso20);

            Iso20ContractVerdict VerdictOver(SignatureType Signature)
            {

                var header = new MessageHeaderType(SessionID: new Byte[8], TimeStamp: 1_700_000_000UL, Signature: Signature);

                return Iso20ContractCheck.Evaluate(
                           new CertificateInstallationRes(header,
                                                          ResponseCode.OK,
                                                          Processing.Finished,
                                                          new CertificateChainType(service.RawData, SubCertificates: null),
                                                          data,
                                                          RemainingContractCertificateChains: 0),
                           Signature
                       );

            }

            Assert.Multiple(() => {
                Assert.That(VerdictOver(combined),    Is.EqualTo(new Iso20ContractVerdict(true, 1, true, true)));
                Assert.That(VerdictOver(standalone),  Is.EqualTo(new Iso20ContractVerdict(true, 1, true, true)));
                Assert.That(VerdictOver(forged),      Is.EqualTo(new Iso20ContractVerdict(true, 1, true, false)));
            });

        }

        #endregion

    }

}
