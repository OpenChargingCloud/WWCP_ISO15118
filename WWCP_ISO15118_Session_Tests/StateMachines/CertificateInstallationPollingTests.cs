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

using cloud.charging.open.protocols.ISO15118.EXI.Dispatch;
using cloud.charging.open.protocols.ISO15118.Session;
using cloud.charging.open.protocols.ISO15118.Simulation;
using cloud.charging.open.protocols.ISO15118.StateMachines.Iso20;
using cloud.charging.open.protocols.ISO15118_20.CommonMessages;
using cloud.charging.open.protocols.ISO15118_20.CommonMessages.Generated;

namespace cloud.charging.open.protocols.ISO15118.Tests.StateMachines;

/// <summary>
/// The -20 certificate installation at a station whose contract comes from a backend: it answers
/// <c>Ongoing</c> with filler in the mandatory fields until the backend has delivered, or gives up with a
/// <c>WARNING_*</c>. Our own station issues at once, so no loopback session contained either; EVerest's
/// <c>Evse15118D20</c> always starts with <c>Ongoing</c>, and its filler is what is used here.
/// </summary>
[TestFixture]
public class CertificateInstallationPollingTests
{

    #region (private) BackendStation

    /// <summary>A station that answers the first <paramref name="Waits"/> requests with <c>Ongoing</c>, and
    /// then with its contract, or with <paramref name="RefuseWith"/>.</summary>
    private sealed class BackendStation(Int32 Waits, ResponseCode? RefuseWith = null, Byte Remaining = 0)

        : Secc20Dc(TimeSpan.FromSeconds(60), TimeProvider.System)

    {

        public List<CertificateInstallationReq> Requests { get; } = [];

        public override (MessageSet Set, object Response) Handle(MessageSet set, object request)
        {

            var (answeredOn, response) = base.Handle(set, request);

            if (request is not CertificateInstallationReq asked || response is not CertificateInstallationRes issued)
                return (answeredOn, response);

            Requests.Add(asked);

            if (Requests.Count <= Waits)
                return (answeredOn, Filler(issued, ResponseCode.OK, Processing.Ongoing));

            return (answeredOn, RefuseWith is { } code
                                    ? Filler(issued, code, Processing.Finished)
                                    : issued with { RemainingContractCertificateChains = Remaining });

        }

        private static CertificateInstallationRes Filler(CertificateInstallationRes issued, ResponseCode code, Processing processing)
            => issued with {
                   Header                 = issued.Header with { Signature = null },
                   ResponseCode           = code,
                   EVSEProcessing         = processing,
                   CPSCertificateChain    = new CertificateChainType([], SubCertificates: null),
                   SignedInstallationData = new SignedInstallationDataType("id", new ContractCertificateChainType([], new SubCertificatesType([[]])),
                                                                           EcdhCurve.SECP521, new Byte[133],
                                                                           SECP521_EncryptedPrivateKey: new Byte[94],
                                                                           X448_EncryptedPrivateKey:    null,
                                                                           TPM_EncryptedPrivateKey:     null)
               };

    }

    #endregion

    #region (private static) Run(Station, Configure = null)

    private static async Task<Evcc20Dc> Run(BackendStation Station, Action<Evcc20Dc>? Configure = null)
    {

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var signKey = ECDsa.Create(ECCurve.NamedCurves.nistP521);
        using var oem     = new CertificateRequest("CN=WMIV1234567890ABCDEX", signKey, HashAlgorithmName.SHA512).
                                CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
        using var ecdh    = ECDiffieHellman.Create(signKey.ExportParameters(true));

        var (vehicleEnd, stationEnd) = InMemoryStream.Pair();
        var vehicle = new Evcc20Dc(vehicleEnd, TimeProvider.System, new NoDelay(), TimeSpan.FromSeconds(5)) {
                          CertInstallRequest = new CertInstallEvccOptions(oem.RawData, [], signKey, ecdh)
                      };
        Configure?.Invoke(vehicle);

        var running = Station.RunAsync(stationEnd, timeout.Token);
        try
        {
            await vehicle.RunAsync(timeout.Token);
            await running;
        }
        finally
        {
            await timeout.CancelAsync();
        }

        return vehicle;

    }

    #endregion


    #region TheCarAsksAgainWhileTheStationIsWaiting()

    [Test]
    public async Task TheCarAsksAgainWhileTheStationIsWaiting()
    {

        var station = new BackendStation(Waits: 3);
        var vehicle = await Run(station);

        Assert.Multiple(() => {

            Assert.That(station.IsDone,                         Is.True);
            Assert.That(station.Requests,                       Has.Count.EqualTo(4));
            Assert.That(vehicle.CertInstallRequests,            Is.EqualTo(4));
            Assert.That(vehicle.CertInstallResponseCode,        Is.EqualTo(ResponseCode.OK));
            Assert.That(vehicle.InstalledContractSignatureOk,   Is.True);
            Assert.That(vehicle.InstalledContractCertificate,   Is.Not.Null);
            Assert.That(vehicle.InstalledContractKey,           Is.Not.Null);

            // Unaltered ([V2G20-1578]): the same signature over the same body.
            var first = station.Requests[0];
            foreach (var again in station.Requests.Skip(1))
            {
                Assert.That(again.Header.Signature!.SignatureValue.Value,           Is.EqualTo(first.Header.Signature!.SignatureValue.Value));
                Assert.That(again.OEMProvisioningCertificateChain.Certificate,      Is.EqualTo(first.OEMProvisioningCertificateChain.Certificate));
                Assert.That(again.MaximumContractCertificateChains,                 Is.EqualTo(first.MaximumContractCertificateChains));
            }

            // The header still tells the time ([V2G20-1537]).
            Assert.That(station.Requests.Select(request => request.Header.TimeStamp), Is.Ordered);

        });

        vehicle.InstalledContractKey?.Dispose();

    }

    #endregion

    #region AWarningLeavesTheCarWithoutAContractAndStillCharging(...)

    [TestCase(ResponseCode.WARNING_NoCertificateAvailable, 2)]
    [TestCase(ResponseCode.WARNING_eMSPUnknown,            0)]
    public async Task AWarningLeavesTheCarWithoutAContractAndStillCharging(ResponseCode Refusal, Int32 Waits)
    {

        var station = new BackendStation(Waits, Refusal);
        var vehicle = await Run(station);

        // [V2G20-1580]: nothing in the answer counts but the code, and the car authorizes without a contract.
        Assert.Multiple(() => {
            Assert.That(station.IsDone,                         Is.True);
            Assert.That(station.Requests,                       Has.Count.EqualTo(Waits + 1));
            Assert.That(vehicle.CertInstallResponseCode,        Is.EqualTo(Refusal));
            Assert.That(vehicle.InstalledContractVerdict,       Is.Null);
            Assert.That(vehicle.InstalledContractCertificate,   Is.Null);
            Assert.That(vehicle.InstalledContractKey,           Is.Null);
            Assert.That(vehicle.AuthorizationMode,              Is.EqualTo("eim"));
        });

    }

    #endregion

    #region TheCarAskedForOneContractAndStopsThere()

    [Test]
    public async Task TheCarAskedForOneContractAndStopsThere()
    {

        var station = new BackendStation(Waits: 0, Remaining: 2);
        var vehicle = await Run(station);

        // [V2G20-2571]: it named a maximum of one.
        Assert.Multiple(() => {
            Assert.That(station.IsDone,                         Is.True);
            Assert.That(station.Requests,                       Has.Count.EqualTo(1));
            Assert.That(vehicle.InstalledContractKey,           Is.Not.Null);
        });

        vehicle.InstalledContractKey?.Dispose();

    }

    #endregion

    #region AStationThatNeverFinishesIsGivenUpOn()

    [Test]
    public async Task AStationThatNeverFinishesIsGivenUpOn()
    {

        var station = new BackendStation(Waits: Int32.MaxValue);

        var aborted = await Assert.ThrowsAsync<SessionAborted>(() => Run(station, vehicle => vehicle.OngoingTimeout = TimeSpan.FromMilliseconds(200)));

        Assert.That(aborted!.Message, Does.Contain("CertificateInstallation"));

    }

    #endregion

}
