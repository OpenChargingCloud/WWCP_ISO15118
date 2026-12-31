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
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using cloud.charging.open.protocols.ISO15118.EXI.Dispatch;
using cloud.charging.open.protocols.ISO15118.Security;
using cloud.charging.open.protocols.ISO15118.Session;
using cloud.charging.open.protocols.ISO15118.StateMachines;
using cloud.charging.open.protocols.ISO15118.StateMachines.Iso2;
using cloud.charging.open.protocols.ISO15118.StateMachines.Iso20;

using Iso2  = cloud.charging.open.protocols.ISO15118_2.Generated;
using Iso20 = cloud.charging.open.protocols.ISO15118_20.CommonMessages.Generated;

namespace cloud.charging.open.protocols.ISO15118.Tests.StateMachines;

/// <summary>
/// Which V2G roots a car says it has when it asks for a contract. Until 2026-12-31 it named one invented
/// root whatever it had been given, so an issuer that picks its chain by that list picked for another car.
/// </summary>
[TestFixture]
public class V2GRootIdsTests
{

    #region (private) Certificates and stations

    private static readonly DateTimeOffset From = DateTimeOffset.UtcNow.AddDays(-1);
    private static readonly DateTimeOffset To   = DateTimeOffset.UtcNow.AddYears(2);

    /// <summary>A self-signed root. .NET takes a name in the order it is printed in, most specific part first.</summary>
    private static X509Certificate2 Root(X500DistinguishedName name, params Byte[] serial)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request   = new CertificateRequest(name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return request.Create(name, X509SignatureGenerator.CreateForECDsa(key), From, To, serial);
    }

    private static X509Certificate2 Root(String name, params Byte[] serial) => Root(new X500DistinguishedName(name), serial);

    private sealed class ListeningIso2Station()

        : Secc2(PowerMode.Ac, TimeSpan.FromSeconds(60), TimeProvider.System)

    {

        public List<Iso2.ListOfRootCertificateIDsType> Named { get; } = [];

        public override Iso2.V2G_Message Handle(Iso2.V2G_Message request)
        {
            if (request.Body.BodyElement is Iso2.CertificateInstallationReqType installation)
                Named.Add(installation.ListOfRootCertificateIDs);
            return base.Handle(request);
        }

    }

    private sealed class ListeningIso20Station()

        : Secc20Dc(TimeSpan.FromSeconds(60), TimeProvider.System)

    {

        public List<Iso20.ListOfRootCertificateIDsType> Named { get; } = [];

        public override (MessageSet Set, object Response) Handle(MessageSet set, object request)
        {
            if (request is Iso20.CertificateInstallationReq installation)
                Named.Add(installation.ListOfRootCertificateIDs);
            return base.Handle(set, request);
        }

    }

    #endregion


    #region ARootIsNamedAsRfc4514HasIt()

    [Test]
    public void ARootIsNamedAsRfc4514HasIt()
    {

        // The name EVerest's PKI script gives its V2G root, and a name whose parts need escaping.
        using var everest = Root("CN=V2GRootCA, O=EVerest, C=DE, DC=V2G", 0x01);
        using var comma   = Root("CN=\"Root, the first\", O=GraphDefined", 0x02);

        Assert.That(V2GRootIds.Of([everest.RawData, comma.RawData]),
                    Is.EqualTo(new[] {
                        ("CN=V2GRootCA,O=EVerest,C=DE,DC=V2G",   new BigInteger(1)),
                        (@"CN=Root\, the first,O=GraphDefined", new BigInteger(2))
                    }));

    }

    #endregion

    #region ALongSerialNumberStaysWholeAndPositive()

    [Test]
    public void ALongSerialNumberStaysWholeAndPositive()
    {

        // Twenty bytes, the most RFC 5280 allows. The first is below 0x80, as in every positive DER integer.
        Byte[] serial = [ 0x7F, 0xFF, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19 ];
        using var root = Root("CN=Root", serial);

        // And one whose value has its top bit set: DER puts a zero in front, which is not part of the number.
        using var high = Root("CN=Root", 0x00, 0xFE);

        Assert.Multiple(() => {
            Assert.That(V2GRootIds.Of([root.RawData])[0].SerialNumber, Is.EqualTo(new BigInteger(serial, isUnsigned: true, isBigEndian: true)));
            Assert.That(V2GRootIds.Of([high.RawData])[0].SerialNumber, Is.EqualTo(new BigInteger(254)));
        });

    }

    #endregion

    #region TheListIsNeverEmptyAndNeverLongerThanTheSchemaAllows()

    [Test]
    public void TheListIsNeverEmptyAndNeverLongerThanTheSchemaAllows()
    {

        var many = Enumerable.Range(1, 25).Select(i => { using var root = Root($"CN=Root {i}", (Byte) i); return root.RawData; }).ToArray();
        var ids  = V2GRootIds.Of(many);

        Assert.Multiple(() => {
            Assert.That(V2GRootIds.Of(null), Is.EqualTo(new[] { (V2GRootIds.DevRootName, BigInteger.One) }));
            Assert.That(V2GRootIds.Of([]),   Is.EqualTo(new[] { (V2GRootIds.DevRootName, BigInteger.One) }));
            Assert.That(ids,                 Has.Count.EqualTo(20));
            Assert.That(ids[19].IssuerName,  Is.EqualTo("CN=Root 20"));
        });

    }

    #endregion

    #region OnlySelfSignedCertificatesAreAnchors()

    [Test]
    public void OnlySelfSignedCertificatesAreAnchors()
    {

        using var key      = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var root     = Root("CN=Root", 0x01);
        using var subCA    = new CertificateRequest("CN=Sub-CA", key, HashAlgorithmName.SHA256).
                                 Create(root.SubjectName, X509SignatureGenerator.CreateForECDsa(key), From, To, [ 0x02 ]);

        // --trust-roots may hold intermediates that a peer does not send. They are not roots this car has.
        var validator = new V2GChainValidator([ subCA, root ]);

        Assert.That(validator.Anchors, Is.EqualTo(new[] { root.RawData }));

    }

    #endregion

    #region TheIso2CarNamesTheRootsItHas(NumberOfRoots)

    [TestCase( 0)]
    [TestCase( 2)]
    [TestCase(20)]
    public async Task TheIso2CarNamesTheRootsItHas(Int32 NumberOfRoots)
    {

        var roots = Roots(NumberOfRoots);

        using var timeout   = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var signKey   = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var agreement = ECDiffieHellman.Create(signKey.ExportParameters(true));
        using var oem       = new CertificateRequest("CN=WMIV1234567890ABCDEX", signKey, HashAlgorithmName.SHA256).CreateSelfSigned(From, To);

        var (vehicleEnd, stationEnd) = InMemoryStream.Pair();
        var station = new ListeningIso2Station { OfferCertificateService = true };
        var vehicle = new Evcc2(vehicleEnd, PowerMode.Ac, TimeProvider.System, new NoDelay(), TimeSpan.FromSeconds(5)) {
                          CertInstallRequest = new Iso2CertInstallOptions(oem.RawData, signKey, agreement, V2GRoots: roots)
                      };

        var running = station.RunAsync(stationEnd, timeout.Token);
        await vehicle.RunAsync(timeout.Token);
        vehicleEnd.Dispose();
        await running;

        Assert.Multiple(() => {
            Assert.That(station.Named, Has.Count.EqualTo(1));
            Assert.That(station.Named[0].RootCertificateID.Select(id => (id.X509IssuerName, id.X509SerialNumber)), Is.EqualTo(V2GRootIds.Of(roots)));
            Assert.That(station.CertInstall!.SignatureOk,       Is.True, "the list is part of what the car signs");
            Assert.That(vehicle.InstalledContractSignatureOk,   Is.True);
        });

        vehicle.InstalledContractKey?.Dispose();

    }

    #endregion

    #region TheIso20CarNamesTheRootsItHas(NumberOfRoots)

    [TestCase( 0)]
    [TestCase( 2)]
    [TestCase(20)]
    public async Task TheIso20CarNamesTheRootsItHas(Int32 NumberOfRoots)
    {

        var roots = Roots(NumberOfRoots);

        using var timeout   = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var signKey   = ECDsa.Create(ECCurve.NamedCurves.nistP521);
        using var agreement = ECDiffieHellman.Create(signKey.ExportParameters(true));
        using var oem       = new CertificateRequest("CN=WMIV1234567890ABCDEX", signKey, HashAlgorithmName.SHA512).CreateSelfSigned(From, To);

        var (vehicleEnd, stationEnd) = InMemoryStream.Pair();
        var station = new ListeningIso20Station();
        var vehicle = new Evcc20Dc(vehicleEnd, TimeProvider.System, new NoDelay(), TimeSpan.FromSeconds(5)) {
                          CertInstallRequest = new CertInstallEvccOptions(oem.RawData, [], signKey, agreement, V2GRoots: roots)
                      };

        var running = station.RunAsync(stationEnd, timeout.Token);
        await vehicle.RunAsync(timeout.Token);
        await running;

        Assert.Multiple(() => {
            Assert.That(station.Named, Has.Count.EqualTo(1));
            Assert.That(station.Named[0].RootCertificateID.Select(id => (id.X509IssuerName, id.X509SerialNumber)), Is.EqualTo(V2GRootIds.Of(roots)));
            Assert.That(vehicle.InstalledContractSignatureOk,   Is.True);
        });

        vehicle.InstalledContractKey?.Dispose();

    }

    private static Byte[][] Roots(Int32 number)
        => Enumerable.Range(1, number).
                      Select(i => { using var root = Root($"CN=V2GRootCA {i}, O=A Certificate Authority With A Long Name, C=DE, DC=V2G", (Byte) i);
                                    return root.RawData; }).
                      ToArray();

    #endregion

}
