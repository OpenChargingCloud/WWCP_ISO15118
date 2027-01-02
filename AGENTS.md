# WWCP_ISO15118

The ISO 15118 stack in C# / .NET 11: the EXI codec, the EVCC and SECC state machines for -2 and -20, and what
runs before them (SLAC, SDP, TLS, the V2G PKI). A conformance and research peer, not a product for a real
charger.

## Orientation

- `README.md` — which project does what, and what the stack deliberately is not.
- `SCHEMAS.md` — where the ISO schemas come from and why they are not here.
- `SecurityResearch.md` — the papers and disclosures behind the attack code.
- `WWCP_ISO15118_EXI_SourceGenerator/` — turns the schemas into codecs during the build. The result is in
  `obj/…/generated/` and is never checked in.
- `WWCP_ISO15118_Session/` — `StateMachines/Iso2` and `Iso20`, `Security`, `Transport`, `Metering`.
- `WWCP_ISO15118_SECC/`, `WWCP_ISO15118_EVCC/` — a station and a car to run, each with its own README.
- `old/` — earlier code, kept for reference. Do not extend it.

**Two repositories sit above this one.** `EVSimulatorApp` has the apps and the Kotlin, Swift and TypeScript
ports. `ISO15118ConformanceTests` has the loopback and interoperability tests, and generates the vectors the
ports are held to. A change in what goes over the wire usually needs both to follow.

## Build & test

The schemas have to be in the `Schemas/` directories first, or the build stops at `EXIGEN001`.
`tools/download-schemas.sh` fetches them. Running it accepts ISO's licence, so that is for a person to decide.

The codec builds from a clone of its own:

```bash
dotnet test -c Release WWCP_ISO15118.EXI.slnx
```

The session layer does not: SLAC, T1S and the network interfaces reference Hermod as a sibling directory. It
builds where this repository is checked out as `libs/WWCP_ISO15118/` of another one that has `libs/Hermod/` too,
and beside it what Hermod needs: `libs/Styx/`, `libs/TOTP.NET/` and `libs/MetrologicalCBOR.NET/`:

```bash
dotnet test -c Release WWCP_ISO15118_Session_Tests
```

- **Some test projects are in no solution**: `WWCP_ISO15118_SDP_Tests`, `_SLAC_Tests`, `_T1S_Tests` and
  `_V2GTP_Tests`. Name them when you change what they cover, nothing else runs them.
- **`--no-build` tests what was built last**, which may be old for a project that is in no solution.
- **There is no CI here.** The session tests run in the CI of `WWCP_OPCP`, at the commit it pins.
- The tests need no network, no Java and no C toolchain. The reference encoders in `tools/` are for making
  vectors only.

## Ground rules

- **Never change wire semantics speculatively.** Only on a concrete byte difference against a reference
  encoder. The vectors in `WWCP_ISO15118_EXI_Tests/Vectors/` were made with cbV2G and EXIficient.
- **Where cbexigen and the schema disagree, follow the schema.** Which two cases that concerns, and why, is in
  `Directory.Build.props`.
- **The generator fails loudly.** A construct it does not support is a build error, never plausible output.
- **Each message set carries its own copy of `CommonTypes` and XMLDSig.** EXI grammars are built per set, so do
  not merge them.
- **ISO text and ISO schemas never enter the repository.** Cite the clause, such as `[V2G2-1020]`, and
  paraphrase. `*.xsd` is ignored by git for this reason.
- **Cryptography that has to interoperate gets values from other software.** A round trip through our own code
  proves nothing: the key wrapping of both protocols passed one for months and was wrong.
- **The codec does not check lengths and other limits of the schema.** What we send has to keep them. A dev
  eMAID of 18 characters went unnoticed until a car of someone else refused it.
- **Emit the form of the standard, accept the older one.** The station signs `SignedInfo` in the schema of
  XMLDSig alone. The car still takes the grammar of the message set, and reports which of the two it was.
- **A check that was not made is not a pass.** Results keep "not configured" and "valid" apart.
- **The state machines take their clock and delays from outside** (`TimeProvider`, `IAsyncDelay`). No
  `Task.Delay` or `DateTime.UtcNow` in them, so that sessions can be tested without waiting.
- **Style**: English everywhere, namespaces below `cloud.charging.open.protocols.ISO15118`, the AGPL header in
  every file, NUnit with `Assert.That`.
