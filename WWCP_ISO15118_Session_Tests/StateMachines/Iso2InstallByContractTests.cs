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
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using cloud.charging.open.protocols.ISO15118.Session;
using cloud.charging.open.protocols.ISO15118.StateMachines;
using cloud.charging.open.protocols.ISO15118.StateMachines.Iso2;
using cloud.charging.open.protocols.ISO15118.StateMachines.Iso20;
using cloud.charging.open.protocols.ISO15118_2;
using cloud.charging.open.protocols.ISO15118_2.Generated;

namespace cloud.charging.open.protocols.ISO15118.Tests.StateMachines;

/// <summary>
/// In -2 a contract is installed in a session that pays by contract, and the next message presents the
/// contract that was just installed ([V2G2-551], [V2G2-500], [V2G2-554]). Until 2026-12-31 our car paid
/// externally and installed one all the same, and our station went along with it. EVerest's had not.
/// </summary>
[TestFixture]
public class Iso2InstallByContractTests
{

    #region (private) The two sides

    private static readonly DateTimeOffset From = DateTimeOffset.UtcNow.AddDays(-1);
    private static readonly DateTimeOffset To   = DateTimeOffset.UtcNow.AddYears(1);

    /// <summary>A P-256 certificate and its key, for signing and for having an answer wrapped for it.</summary>
    private sealed class Identity : IDisposable
    {

        public Byte[]           Certificate    { get; }
        public ECDsa            SignKey        { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public ECDiffieHellman  KeyAgreement   { get; }

        public Identity(String commonName)
        {
            KeyAgreement    = ECDiffieHellman.Create(SignKey.ExportParameters(true));
            using var leaf  = new CertificateRequest($"CN={commonName}", SignKey, HashAlgorithmName.SHA256).CreateSelfSigned(From, To);
            Certificate     = leaf.RawData;
        }

        public void Dispose() { SignKey.Dispose(); KeyAgreement.Dispose(); }

    }

    /// <summary>A station that keeps what it was asked, and can be made to offer less or to sign badly.</summary>
    private sealed class Station() : Secc2(PowerMode.Ac, TimeSpan.FromSeconds(60), TimeProvider.System)
    {

        public List<BodyBaseType>  Requests          { get; } = [];
        public PaymentOption[]?    OnlyOffers        { get; init; }
        public Boolean             SignsBadly        { get; init; }
        public Int16[]?            OnlyNames         { get; init; }

        public override V2G_Message Handle(V2G_Message request)
        {

            Requests.Add(request.Body.BodyElement!);
            var response = base.Handle(request);

            return response.Body.BodyElement switch
            {

                ServiceDiscoveryResType discovery when OnlyOffers is not null
                    => response with { Body = new BodyType(discovery with { PaymentOptionList = new PaymentOptionListType(OnlyOffers) }) },

                // The list is left out where it would be empty.
                ServiceDetailResType    detail    when OnlyNames  is not null
                    => response with { Body = new BodyType(detail with { ServiceParameterList = OnlyNames.Length == 0
                           ? null
                           : new ServiceParameterListType([.. detail.ServiceParameterList!.ParameterSet.Where(set => OnlyNames.Contains(set.ParameterSetID))]) }) },

                _   => response

            };

        }

        // Another eMAID than the one that was signed.
        protected override (CertificateInstallationResType, SignatureType) IssueContract(CertificateInstallationReqType request, X509Certificate2? receiver)
        {
            var (response, signature) = base.IssueContract(request, receiver);
            return (SignsBadly ? response with { EMAID = new EMAIDType(response.EMAID.Id, "DEVANC00000002") } : response, signature);
        }

        public String[] Names
            => [.. Requests.Select(request => request.GetType().Name.Replace("ReqType", ""))];

        public T Only<T>() where T : BodyBaseType
            => Requests.OfType<T>().Single();

    }

    private static async Task<Evcc2> Run(Station station, Action<Evcc2> setup)
    {

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (vehicleEnd, stationEnd) = InMemoryStream.Pair();
        var vehicle = new Evcc2(vehicleEnd, PowerMode.Ac, TimeProvider.System, new NoDelay(), TimeSpan.FromSeconds(5));
        setup(vehicle);

        var running = station.RunAsync(stationEnd, timeout.Token);
        await vehicle.RunAsync(timeout.Token);
        vehicleEnd.Dispose();
        await running;

        return vehicle;

    }

    private static Iso2CertInstallOptions Install(Identity oem)
        => new (oem.Certificate, oem.SignKey, oem.KeyAgreement);

    private static Iso2CertInstallOptions Update(Identity contract, String emaid)
        => new (contract.Certificate, contract.SignKey, contract.KeyAgreement, Iso2CertificateAction.Update, emaid);

    private static PncEvccOptions Contract(Identity contract)
        => new (contract.Certificate, [], contract.SignKey);

    #endregion


    #region The car

    [Test]
    public async Task ACarWithoutAContractInstallsOneAndPaysWithIt()
    {

        using var oem = new Identity("WMIV1234567890ABCDEX");
        var station   = new Station { OfferCertificateService = true };
        var vehicle   = await Run(station, car => car.CertInstallRequest = Install(oem));

        Assert.Multiple(() => {

            Assert.That(station.Names.Take(7),
                        Is.EqualTo(new[] { "SessionSetup", "ServiceDiscovery", "ServiceDetail", "PaymentServiceSelection",
                                           "CertificateInstallation", "PaymentDetails", "Authorization" }));

            Assert.That(station.Only<ServiceDetailReqType>().ServiceID, Is.EqualTo(Secc2.CertificateServiceId));

            Assert.That(station.Only<PaymentServiceSelectionReqType>().SelectedPaymentOption, Is.EqualTo(PaymentOption.Contract));
            Assert.That(station.Only<PaymentDetailsReqType>().EMAID,                          Is.EqualTo(vehicle.InstalledEmaid));
            Assert.That(station.Only<PaymentDetailsReqType>().ContractSignatureCertChain.Certificate,
                        Is.EqualTo(vehicle.InstalledContractCertificate));

            // The issued contract has no Sub-CA. The element is left out then, it may not be empty.
            Assert.That(station.Only<PaymentDetailsReqType>().ContractSignatureCertChain.SubCertificates, Is.Null);

            Assert.That(vehicle.AuthorizationMode,        Is.EqualTo("pnc-signed"));
            Assert.That(station.PnCAuth!.SignatureOk,     Is.True, "signed with the key that was unwrapped");
            Assert.That(station.PnCAuth.ChallengeOk,      Is.True);
            Assert.That(station.MeteringReceipts,         Is.Not.Empty.And.All.Matches<Iso2ReceiptResult>(receipt => receipt.SignatureOk));

        });

        vehicle.InstalledContractKey!.Dispose();

    }

    /// <summary>The renewal, for a car that has nothing else and for one that would have paid with the old one.</summary>
    [Test]
    public async Task ARenewedContractIsUsedAtOnce([Values] Boolean TheCarAlsoPaysWithTheOldOne)
    {

        using var old = new Identity("DEVANC00000009");
        var station   = new Station { OfferCertificateService = true };
        var vehicle   = await Run(station, car => {
                                               car.CertInstallRequest = Update(old, "DEVANC00000009");
                                               car.Pnc                = TheCarAlsoPaysWithTheOldOne ? Contract(old) : null;
                                           });

        var presented = station.Only<PaymentDetailsReqType>().ContractSignatureCertChain.Certificate;

        Assert.Multiple(() => {
            Assert.That(presented,                     Is.EqualTo(vehicle.InstalledContractCertificate));
            Assert.That(presented,                     Is.Not.EqualTo(old.Certificate));
            Assert.That(station.PnCAuth!.SignatureOk,  Is.True);
        });

        vehicle.InstalledContractKey!.Dispose();

    }

    /// <summary>No service, or no payment by contract: nothing to install, and the car pays externally.</summary>
    [Test]
    public async Task AStationThatCannotIssueOneIsNotAsked([Values] Boolean TheServiceIsListed)
    {

        using var oem = new Identity("WMIV1234567890ABCDEX");
        var station   = new Station { OfferCertificateService = TheServiceIsListed,
                                      OnlyOffers              = TheServiceIsListed ? [ PaymentOption.ExternalPayment ] : null };
        var vehicle   = await Run(station, car => car.CertInstallRequest = Install(oem));

        Assert.Multiple(() => {
            Assert.That(station.Names,                  Does.Not.Contain("CertificateInstallation").And.Not.Contain("ServiceDetail"));
            Assert.That(vehicle.CertificateParameterSetsOffered, Is.Null);
            Assert.That(station.Only<PaymentServiceSelectionReqType>().SelectedPaymentOption,                 Is.EqualTo(PaymentOption.ExternalPayment));
            Assert.That(station.Only<PaymentServiceSelectionReqType>().SelectedServiceList.SelectedService,   Has.Count.EqualTo(1));
            Assert.That(vehicle.AuthorizationMode,      Is.EqualTo("eim"));
            Assert.That(vehicle.InstalledContractKey,   Is.Null);
        });

    }

    /// <summary>What the station can do is in the answer to ServiceDetailReq ([V2G2-496], [V2G2-497]): one that
    /// only updates is not asked for a first contract, one that only installs not for a renewal.</summary>
    [Test]
    public async Task AServiceThatDoesNotNameTheSetIsNotSelected([Values] Boolean TheCarHasAContract, [Values(0, 1)] Int32 Named)
    {

        using var oem      = new Identity("WMIV1234567890ABCDEX");
        using var contract = new Identity("DEVANC00000009");
        var station        = new Station { OfferCertificateService = true, OnlyNames = Named == 0 ? [] : [ (Int16) (TheCarHasAContract ? 1 : 2) ] };
        var vehicle        = await Run(station, car => {
                                                    car.CertInstallRequest = TheCarHasAContract ? Update(contract, "DEVANC00000009") : Install(oem);
                                                    car.Pnc                = TheCarHasAContract ? Contract(contract) : null;
                                                });

        Assert.Multiple(() => {
            Assert.That(station.Names,                                 Does.Contain("ServiceDetail"));
            Assert.That(station.Names.Any(name => name.StartsWith("Certificate")), Is.False);
            Assert.That(station.CertificateServiceSelected,            Is.False);
            Assert.That(vehicle.CertificateParameterSetsOffered,       Has.Count.EqualTo(Named));
            Assert.That(vehicle.AuthorizationMode,                     Is.EqualTo(TheCarHasAContract ? "pnc-signed" : "eim"));
        });

    }

    /// <summary>[V2G2-896]: what is not signed as it should be is discarded.</summary>
    [Test]
    public void AContractThatIsNotProperlySignedPaysForNothing()
    {

        using var oem = new Identity("WMIV1234567890ABCDEX");
        var station   = new Station { OfferCertificateService = true, SignsBadly = true };

        Assert.That(() => Run(station, car => car.CertInstallRequest = Install(oem)),
                    Throws.TypeOf<SessionAborted>().With.Message.Contains("signature"));

        Assert.That(station.Names, Does.Not.Contain("PaymentDetails"));

    }

    [Test]
    public async Task ACarThatHasAnotherContractFallsBackOnThatOne()
    {

        using var oem      = new Identity("WMIV1234567890ABCDEX");
        using var contract = new Identity("DEVANC00000009");
        var station        = new Station { OfferCertificateService = true, SignsBadly = true };
        var vehicle        = await Run(station, car => { car.CertInstallRequest = Install(oem); car.Pnc = Contract(contract); });

        Assert.Multiple(() => {
            Assert.That(vehicle.InstalledContractSignatureOk,   Is.False);
            Assert.That(station.Only<PaymentDetailsReqType>().ContractSignatureCertChain.Certificate, Is.EqualTo(contract.Certificate));
            Assert.That(station.PnCAuth!.SignatureOk,           Is.True);
        });

        vehicle.InstalledContractKey!.Dispose();

    }

    #endregion

    #region The station

    private static V2G_Message Ask(Station station, BodyBaseType body)
        => station.Handle(new V2G_Message(new MessageHeaderType(station.SessionId, Notification: null, Signature: null), new BodyType(body)));

    private static PaymentServiceSelectionReqType WithTheService(PaymentOption option)
        => new (option,
                new SelectedServiceListType([ new SelectedServiceType(1, null),
                                              new SelectedServiceType(Secc2.CertificateServiceId, Secc2.CertificateInstallationParameterSetId) ]));

    /// <summary>After an external payment the one request that follows is AuthorizationReq, and any other ends
    /// the session ([V2G2-551], [V2G2-538], [V2G2-539]). This station has no refusal to put into a
    /// CertificateInstallationRes, so it hangs up.</summary>
    [Test]
    public void ACarPayingExternallyIsIssuedNoContract()
    {

        using var oem = new Identity("WMIV1234567890ABCDEX");
        var station   = new Station { OfferCertificateService = true };

        Ask(station, new SessionSetupReqType([ 1, 2, 3, 4, 5, 6 ]));
        Ask(station, new ServiceDiscoveryReqType(null, null));
        Ask(station, WithTheService(PaymentOption.ExternalPayment));

        Assert.That(() => Ask(station, new CertificateInstallationReqType("id1", oem.Certificate,
                              new ListOfRootCertificateIDsType([ new X509IssuerSerialType("CN=V2GRootCA (dev)", 1) ]))),
                    Throws.TypeOf<SessionAborted>().With.Message.Contains("Authorization"));

        Assert.Multiple(() => {
            Assert.That(station.SequenceErrorAt,    Is.EqualTo("CertificateInstallationReq"));
            Assert.That(station.CertInstall,        Is.Null);
        });

    }

    /// <summary>[V2G2-551] allows the request after any selection of Contract, also of the charge service alone.</summary>
    [Test]
    public void ACarPayingByContractNeedNotSelectTheService([Values] Boolean TheStationIssuesContracts)
    {

        using var oem = new Identity("WMIV1234567890ABCDEX");
        var station   = new Station { OfferCertificateService = TheStationIssuesContracts };
        var request   = new CertificateInstallationReqType("id1", oem.Certificate,
                            new ListOfRootCertificateIDsType([ new X509IssuerSerialType("CN=V2GRootCA (dev)", 1) ]));

        Ask(station, new SessionSetupReqType([ 1, 2, 3, 4, 5, 6 ]));
        Ask(station, new ServiceDiscoveryReqType(null, null));
        Ask(station, new PaymentServiceSelectionReqType(PaymentOption.Contract, new SelectedServiceListType([ new SelectedServiceType(1, null) ])));

        if (TheStationIssuesContracts)
            Assert.That(((CertificateInstallationResType) Ask(station, request).Body.BodyElement!).ResponseCode, Is.EqualTo(ResponseCode.OK));
        else
            Assert.That(() => Ask(station, request), Throws.TypeOf<SessionAborted>());

    }

    /// <summary>Selecting the service while paying externally costs the car nothing as long as it leaves it at that.</summary>
    [Test]
    public void ACarPayingExternallyGoesStraightToAuthorization()
    {

        var station = new Station { OfferCertificateService = true };

        Ask(station, new SessionSetupReqType([ 1, 2, 3, 4, 5, 6 ]));
        Ask(station, new ServiceDiscoveryReqType(null, null));
        Ask(station, WithTheService(PaymentOption.ExternalPayment));

        Assert.That(((AuthorizationResType) Ask(station, new AuthorizationReqType(null, null)).Body.BodyElement!).ResponseCode,
                    Is.EqualTo(ResponseCode.OK));

    }

    /// <summary>A resumed session offers the payment option it had ([V2G2-741]). If that is the external one,
    /// there is no contract to install in it.</summary>
    [Test]
    public void AResumedSessionListsTheServiceOnlyIfItIsPaidByContract([Values] PaymentOption option)
    {

        Byte[] id   = [ 1, 2, 3, 4, 5, 6, 7, 8 ];
        var station = new Station { OfferCertificateService = true };
        var limit   = new PMaxScheduleEntryType(new RelativeTimeIntervalType(0, 3600), PhysicalValue.Of(11_040, UnitSymbol.W));
        station.OfferResume(new ResumableSession(id, null, 0,
                                Iso2Terms: new Iso2ResumeTerms(option,
                                                               new SAScheduleListType([ new SAScheduleTupleType(1, new PMaxScheduleType([ limit ]), null) ]),
                                                               1, DateTimeOffset.UtcNow)));

        station.Handle(new V2G_Message(new MessageHeaderType(id, null, null), new BodyType(new SessionSetupReqType([ 1, 2, 3, 4, 5, 6 ]))));
        var discovery = (ServiceDiscoveryResType) Ask(station, new ServiceDiscoveryReqType(null, null)).Body.BodyElement!;

        Assert.That(discovery.ServiceList is not null, Is.EqualTo(option == PaymentOption.Contract));

    }

    #endregion

}
