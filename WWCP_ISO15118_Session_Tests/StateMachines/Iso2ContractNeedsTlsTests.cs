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

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using cloud.charging.open.protocols.ISO15118.Sap;
using cloud.charging.open.protocols.ISO15118.Session;
using cloud.charging.open.protocols.ISO15118.StateMachines;
using cloud.charging.open.protocols.ISO15118.StateMachines.Iso2;
using cloud.charging.open.protocols.ISO15118.StateMachines.Iso20;
using cloud.charging.open.protocols.ISO15118_2;
using cloud.charging.open.protocols.ISO15118_2.Generated;

namespace cloud.charging.open.protocols.ISO15118.Tests.StateMachines;

/// <summary>
/// Without TLS a -2 session is paid externally: the station offers nothing else ([V2G2-632], [V2G2-634]), and
/// the car takes nothing else even where it is offered ([V2G2-633], [V2G2-635]). Until 2026-12-31 neither of
/// ours knew what it was running over.
/// </summary>
[TestFixture]
public class Iso2ContractNeedsTlsTests
{

    #region (private) The two sides

    /// <summary>A P-256 key and a certificate that serves as contract, OEM and server certificate alike.</summary>
    private sealed class Identity : IDisposable
    {

        public ECDsa             Key          { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public ECDiffieHellman   Agreement    { get; }
        public X509Certificate2  Certificate  { get; }

        public Identity(String commonName)
        {
            Agreement   = ECDiffieHellman.Create(Key.ExportParameters(true));
            Certificate = new CertificateRequest($"CN={commonName}", Key, HashAlgorithmName.SHA256).
                              CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        }

        public PncEvccOptions          Contract    => new (Certificate.RawData, [], Key);
        public Iso2CertInstallOptions  Provision   => new (Certificate.RawData, Key, Agreement);

        public void Dispose() { Key.Dispose(); Agreement.Dispose(); Certificate.Dispose(); }

    }

    private sealed class Station() : Secc2(PowerMode.Ac, TimeSpan.FromSeconds(60), TimeProvider.System)
    {

        public List<BodyBaseType>  Requests       { get; } = [];
        public PaymentOption[]?    AlwaysOffers   { get; init; }

        public override V2G_Message Handle(V2G_Message request)
        {
            Requests.Add(request.Body.BodyElement!);
            var response = base.Handle(request);
            return AlwaysOffers is not null && response.Body.BodyElement is ServiceDiscoveryResType discovery
                       ? response with { Body = new BodyType(discovery with { PaymentOptionList = new PaymentOptionListType(AlwaysOffers) }) }
                       : response;
        }

        public Boolean WasAsked<T>() where T : BodyBaseType
            => Requests.OfType<T>().Any();

        public PaymentOption Selected
            => Requests.OfType<PaymentServiceSelectionReqType>().Single().SelectedPaymentOption;

    }

    private static T Ask<T>(Secc2 station, BodyBaseType request, Byte[]? sessionId = null) where T : BodyBaseType
        => (T) station.Handle(new V2G_Message(new MessageHeaderType(sessionId ?? station.SessionId, Notification: null, Signature: null),
                                              new BodyType(request))).Body.BodyElement!;

    private static SessionSetupResType Setup(Secc2 station, Byte[]? sessionId = null)
        => Ask<SessionSetupResType>(station, new SessionSetupReqType([ 1, 2, 3, 4, 5, 6 ]), sessionId);

    private static ServiceDiscoveryResType Discover(Secc2 station)
        => Ask<ServiceDiscoveryResType>(station, new ServiceDiscoveryReqType(null, null));

    private static ResponseCode Select(Secc2 station, PaymentOption option)
        => Ask<PaymentServiceSelectionResType>(station, new PaymentServiceSelectionReqType(option,
                                                            new SelectedServiceListType([ new SelectedServiceType(1, null) ]))).ResponseCode;

    /// <summary>One session over the two ends given. What each side runs over is for it to find out, unless
    /// <paramref name="setup"/> says so.</summary>
    private static async Task<Evcc2> Run(Station station, Stream stationEnd, Stream vehicleEnd, Action<Evcc2> setup)
    {

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var vehicle = new Evcc2(vehicleEnd, PowerMode.Ac, TimeProvider.System, new NoDelay(), TimeSpan.FromSeconds(5));
        setup(vehicle);

        var running = station.RunAsync(stationEnd, timeout.Token);
        await vehicle.RunAsync(timeout.Token);
        vehicleEnd.Dispose();
        await running;

        return vehicle;

    }

    private static Task<Evcc2> RunInMemory(Station station, Action<Evcc2> setup)
    {
        var (vehicleEnd, stationEnd) = InMemoryStream.Pair();
        return Run(station, stationEnd, vehicleEnd, setup);
    }

    /// <summary>Both ends of one loopback connection, plain or with TLS on it.</summary>
    private static async Task<(Stream Station, Stream Vehicle)> Connect(X509Certificate2? server)
    {

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var vehicle   = new TcpClient();
        var accepting = listener.AcceptTcpClientAsync();
        await vehicle.ConnectAsync((IPEndPoint) listener.LocalEndpoint);
        var station   = await accepting;

        if (server is null)
            return (station.GetStream(), vehicle.GetStream());

        // Schannel wants a key it can find again, not an ephemeral one.
        using var loaded     = X509CertificateLoader.LoadPkcs12(server.Export(X509ContentType.Pfx), null);
        var       stationTls = new SslStream(station.GetStream());
        var       vehicleTls = new SslStream(vehicle.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);

        await Task.WhenAll(stationTls.AuthenticateAsServerAsync(loaded, clientCertificateRequired: false, SslProtocols.Tls12, checkCertificateRevocation: false),
                           vehicleTls.AuthenticateAsClientAsync("station", null, SslProtocols.Tls12, checkCertificateRevocation: false));

        return (stationTls, vehicleTls);

    }

    #endregion


    #region The station

    /// <summary>What nobody said anything about is not judged: most tests drive a station without a stream.</summary>
    [Test]
    public void WithoutTlsTheStationOffersExternalPaymentAlone([Values] TransportSecurity Transport)
    {

        var station   = new Station { OfferCertificateService = true, Transport = Transport };
        var plain     = Transport == TransportSecurity.None;
        Setup(station);
        var discovery = Discover(station);
        var details   = Ask<ServiceDetailResType>(station, new ServiceDetailReqType(Secc2.CertificateServiceId));

        Assert.Multiple(() => {

            Assert.That(discovery.PaymentOptionList.PaymentOption,
                        Is.EqualTo(plain ? new[] { PaymentOption.ExternalPayment }
                                         : new[] { PaymentOption.Contract, PaymentOption.ExternalPayment }));

            Assert.That(discovery.ServiceList,   plain ? Is.Null : Is.Not.Null, "the certificate service comes with the contract");
            Assert.That(details.ResponseCode,    Is.EqualTo(plain ? ResponseCode.FAILED_ServiceIDInvalid : ResponseCode.OK));

        });

    }

    /// <summary>A car that selects it all the same is refused, and may still pay externally.</summary>
    [Test]
    public void WithoutTlsAContractIsRefused()
    {

        var station = new Station { OfferCertificateService = true, Transport = TransportSecurity.None };
        Setup(station);
        Discover(station);

        Assert.Multiple(() => {
            Assert.That(Select(station, PaymentOption.Contract),        Is.EqualTo(ResponseCode.FAILED_PaymentSelectionInvalid));
            Assert.That(Select(station, PaymentOption.ExternalPayment), Is.EqualTo(ResponseCode.OK));
            Assert.That(Ask<AuthorizationResType>(station, new AuthorizationReqType(null, null)).ResponseCode, Is.EqualTo(ResponseCode.OK));
        });

    }

    /// <summary>
    /// [V2G2-640]: going on without TLS ends the session, so one that was paying by contract is not taken up
    /// again over plain TCP. One that was paid externally is, and so is any over TLS.
    /// </summary>
    [Test]
    public void ASessionPayingByContractIsNotResumedWithoutTls([Values] PaymentOption Paid,
                                                               [Values(TransportSecurity.None, TransportSecurity.Tls12OrLower)] TransportSecurity Transport)
    {

        Byte[] paused   = [ 1, 1, 2, 3, 5, 8, 13, 21 ];
        var    schedule = new SAScheduleListType([ new SAScheduleTupleType(1, new PMaxScheduleType([ new PMaxScheduleEntryType(
                              new RelativeTimeIntervalType(0, 3600), PhysicalValue.Of(11_000, UnitSymbol.W)) ]), SalesTariff: null) ]);
        var    station  = new Station { Transport = Transport };
        station.OfferResume(new ResumableSession(paused, Binding: null, EnergyServiceId: 0,
                                                 Iso2Terms: new Iso2ResumeTerms(Paid, schedule, 1, DateTimeOffset.UtcNow)));

        var joins   = Paid == PaymentOption.ExternalPayment || Transport != TransportSecurity.None;
        var setup   = Setup(station, paused);
        var offered = Discover(station).PaymentOptionList.PaymentOption;

        Assert.Multiple(() => {
            Assert.That(setup.ResponseCode,  Is.EqualTo(joins ? ResponseCode.OK_OldSessionJoined : ResponseCode.OK_NewSessionEstablished));
            Assert.That(station.SessionId,   joins ? Is.EqualTo(paused) : Is.Not.EqualTo(paused));
            Assert.That(offered,             Is.EqualTo(new[] { joins ? Paid : PaymentOption.ExternalPayment }));
        });

    }

    #endregion

    #region The car

    /// <summary>"No matter if the SECC offers also other": this one offers both, and issues contracts.</summary>
    [Test]
    public async Task WithoutTlsTheCarPaysExternallyWhateverIsOffered()
    {

        using var car = new Identity("DEVANC00000009");
        var station   = new Station { OfferCertificateService = true, Transport = TransportSecurity.Tls12OrLower };
        var vehicle   = await RunInMemory(station, evcc => {
                                                       evcc.Transport          = TransportSecurity.None;
                                                       evcc.Pnc                = car.Contract;
                                                       evcc.CertInstallRequest = car.Provision;
                                                   });

        Assert.Multiple(() => {
            Assert.That(station.Selected,                                 Is.EqualTo(PaymentOption.ExternalPayment));
            Assert.That(station.WasAsked<ServiceDetailReqType>(),         Is.False);
            Assert.That(station.WasAsked<CertificateInstallationReqType>(), Is.False);
            Assert.That(vehicle.AuthorizationMode,                        Is.EqualTo("eim"));
            Assert.That(station.IsDone,                                   Is.True);
        });

    }

    [Test]
    public void WithoutTlsTheCarLeavesAStationThatTakesContractsOnly()
    {

        using var car = new Identity("DEVANC00000009");
        var station   = new Station { AlwaysOffers = [ PaymentOption.Contract ] };

        Assert.That(() => RunInMemory(station, evcc => { evcc.Transport = TransportSecurity.None; evcc.Pnc = car.Contract; }),
                    Throws.TypeOf<SessionAborted>().With.Message.Contains("no TLS"));

        Assert.That(station.WasAsked<PaymentServiceSelectionReqType>(), Is.False);

    }

    #endregion

    #region Finding out

    /// <summary>Nobody says what the connection is, and both sides see it: this is what makes the rule hold for
    /// a caller that never heard of it. The car also finds out where the station takes it for TLS.</summary>
    [Test]
    public async Task BothSidesRecogniseTheConnection([Values] Boolean Tls, [Values] Boolean TheOtherSideKnowsBetter)
    {

        using var car     = new Identity("DEVANC00000009");
        using var server  = Tls ? new Identity("station") : null;
        var (stationEnd, vehicleEnd) = await Connect(server?.Certificate);

        var station = new Station { OfferCertificateService = true,
                                    Transport               = TheOtherSideKnowsBetter ? TransportSecurity.Tls12OrLower : TransportSecurity.Unknown };
        var vehicle = await Run(station, stationEnd, vehicleEnd, evcc => evcc.Pnc = car.Contract);

        Assert.Multiple(() => {
            Assert.That(vehicle.Transport,          Is.EqualTo(Tls ? TransportSecurity.Tls12OrLower : TransportSecurity.None));
            Assert.That(station.Selected,           Is.EqualTo(Tls ? PaymentOption.Contract         : PaymentOption.ExternalPayment));
            Assert.That(vehicle.AuthorizationMode,  Is.EqualTo(Tls ? "pnc-signed" : "eim"));
            if (!TheOtherSideKnowsBetter)
                Assert.That(station.Transport,      Is.EqualTo(vehicle.Transport));
        });

    }

    #endregion

}
