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

using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using NUnit.Framework;

using Org.BouncyCastle.Tls;

using cloud.charging.open.protocols.ISO15118.Transport;
using cloud.charging.open.protocols.ISO15118.Transport.BouncyCastle;

using IPPort = org.GraphDefined.Vanaheimr.Hermod.IPPort;

namespace cloud.charging.open.protocols.ISO15118.Tests.Transport;

/// <summary>
/// A station on the managed backend that requires the car's certificate, in both TLS versions that backend
/// speaks. The two carry the <c>CertificateRequest</c> in different structures, so one version working says
/// nothing about the other.
/// </summary>
[TestFixture]
public class TlsClientCertificateTests
{

    // Tls12 against SslStream is the case that shows the request is TLS and not merely what our own client
    // happens to accept.
    [TestCase(SslProtocols.Tls12, TlsBackend.BouncyCastle)]
    [TestCase(SslProtocols.Tls12, TlsBackend.SslStream)]
    [TestCase(SslProtocols.Tls13, TlsBackend.BouncyCastle)]
    public async Task BothEndsAuthenticate(SslProtocols version, TlsBackend carBackend)
    {
        using var stationLeaf = SelfSigned("CN=SECC");
        using var carLeaf     = SelfSigned("CN=Vehicle");
        using var cts         = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        using var listener  = Listen(version, stationLeaf, accepted: carLeaf);
        var accepting       = listener.AcceptAsync(cts.Token);

        await using var car     = await ConnectAsync(listener, version, carBackend, stationLeaf, carLeaf, cts.Token);
        await using var station = await accepting;

        // Read by the station, so the handshake is over on both ends and not only on the car's.
        await car.WriteAsync(new byte[] { 0x42 }, cts.Token);
        await car.FlushAsync(cts.Token);
        var received = new byte[1];
        await station.ReadExactlyAsync(received, cts.Token);

        Assert.Multiple(() =>
        {
            Assert.That(received[0], Is.EqualTo(0x42));
            Assert.That(((BcTlsStream) station).PeerLeafCertificate, Is.EqualTo(carLeaf.RawData));
        });
    }

    // The alert is part of the assertion: certificate_required exists only since TLS 1.3, and RFC 5246
    // §7.4.6 names handshake_failure for the same case.
    [TestCase(SslProtocols.Tls12, AlertDescription.handshake_failure)]
    [TestCase(SslProtocols.Tls13, AlertDescription.certificate_required)]
    public async Task ACarWithoutACertificateIsRefused(SslProtocols version, short alert)
    {
        using var stationLeaf = SelfSigned("CN=SECC");
        using var carLeaf     = SelfSigned("CN=Vehicle");

        var refusal = await Assert.ThrowsAsync<TlsFatalAlert>(() => HandshakeAsync(version, stationLeaf, accepted: carLeaf, presented: null));

        Assert.That(refusal!.AlertDescription, Is.EqualTo(alert));
    }

    [TestCase(SslProtocols.Tls12)]
    [TestCase(SslProtocols.Tls13)]
    public async Task ACarWithTheWrongCertificateIsRefused(SslProtocols version)
    {
        using var stationLeaf = SelfSigned("CN=SECC");
        using var carLeaf     = SelfSigned("CN=Vehicle");
        using var stranger    = SelfSigned("CN=Stranger");

        var refusal = await Assert.ThrowsAsync<TlsFatalAlert>(() => HandshakeAsync(version, stationLeaf, accepted: carLeaf, presented: stranger));

        Assert.That(refusal!.AlertDescription, Is.EqualTo(AlertDescription.bad_certificate));
    }


    /// <summary>Runs one handshake and returns, or throws, what the station made of it.</summary>
    private static async Task HandshakeAsync(SslProtocols version, X509Certificate2 stationLeaf, X509Certificate2 accepted, X509Certificate2? presented)
    {
        using var cts      = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var listener = Listen(version, stationLeaf, accepted);
        var accepting      = listener.AcceptAsync(cts.Token);

        // In TLS 1.3 the car is done before the station has judged its certificate, in 1.2 it is not. So the
        // car's view of a refusal differs, and only the station's is asked for.
        Stream? car = null;
        try { car = await ConnectAsync(listener, version, TlsBackend.BouncyCastle, stationLeaf, presented, cts.Token); }
        catch (IOException) { }

        try { await (await accepting).DisposeAsync(); }
        finally
        {
            if (car is not null)
            {
                // Its close_notify goes to a station that has already hung up.
                try { await car.DisposeAsync(); }
                catch (IOException) { }
            }
        }
    }

    private static TcpV2GListener Listen(SslProtocols version, X509Certificate2 leaf, X509Certificate2 accepted)

        => new (new IPEndPoint(IPAddress.Loopback, 0),
                new TlsOptions {
                    EnabledSslProtocols         = version,
                    Backend                     = TlsBackend.BouncyCastle,
                    ServerCertificate           = leaf,
                    RequireClientCertificate    = true,
                    ClientCertificateValidation = (_, certificate, _, _) => certificate?.GetCertHashString() == accepted.Thumbprint
                });

    private static Task<Stream> ConnectAsync(TcpV2GListener listener, SslProtocols version, TlsBackend backend,
                                             X509Certificate2 station, X509Certificate2? own, CancellationToken ct)

        => TcpV2GClient.ConnectAsync("127.0.0.1",
                                     IPPort.Parse(listener.LocalEndpoint.Port),
                                     new TlsOptions {
                                         EnabledSslProtocols         = version,
                                         Backend                     = backend,
                                         ClientCertificate           = own,
                                         ServerCertificateValidation = (_, certificate, _, _) => certificate?.GetCertHashString() == station.Thumbprint
                                     },
                                     ct: ct);

    private static X509Certificate2 SelfSigned(string subject)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request   = new System.Security.Cryptography.X509Certificates.CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));

        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddHours(1));

        // Exportable, because the managed backend signs in managed code; and through PKCS#12, because
        // SslStream on Windows cannot use an ephemeral key.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), password: null, X509KeyStorageFlags.Exportable);
    }

}
