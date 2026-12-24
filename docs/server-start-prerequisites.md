# HTTPS prerequisites for Windows

[Server start plan](server-start-plan.md) · [Phase 0 · HTTPS and certificate trust](server-start-00-https.md) · [Phase 6 · Live verification](server-start-06-verification.md)

**You can start phase 0 with the .NET toolchain alone.** For a manual check against a real llama-server, generate one local certificate and verify the HTTPS listener using steps 2 and 3. A model is only needed for the later inference tests.

## 1. Check the tools

| Component | Observed during planning | When needed |
| --- | --- | --- |
| .NET SDK and runtime | SDK `11.0.101` and .NET 10 runtime installed | Build and run the `net10.0` projects |
| OpenSSL CLI | Git for Windows includes `C:\Program Files\Git\usr\bin\openssl.exe` (3.2.2) | Generate and inspect the manual certificate |
| llama-server | `C:\llama\llama-server.exe`, build `13665` (`868803eb5`) | Manual handshake and live tests |
| Visual Studio and CMake | Visual Studio 2026 and CMake installed | Only for a source build |
| Local chat GGUF | Choose a small model supporting at least 4096 context tokens | Phase 6 inference tests |

The installed server contains BoringSSL and HTTPS code. Its revision differs from the plan's llama.cpp checkout (`7b923e60a`). Verify each binary you intend to use with a real handshake and record its version. The presence of SSL command-line options alone does not establish TLS support.

## 2. Generate a local server certificate

Use a self-signed X.509 v3 certificate for manual tests. The common name (CN) is a descriptive label. Put each identity in the Subject Alternative Name (SAN) extension so clients can verify both DNS names and IP addresses. See [RFC 9525](https://www.rfc-editor.org/rfc/rfc9525.html#section-4.1) and [OpenSSL certificate extensions](https://docs.openssl.org/3.2/man5/x509v3_config/).

| Setting | Recommended test value |
| --- | --- |
| Subject | `CN=llama-server local test` |
| DNS SAN | `localhost` |
| IP SANs | `127.0.0.1` and `::1` |
| Key and signature | RSA 2048 bits, SHA-256 |
| Validity | 90 days |
| Basic constraints | Critical, `CA:FALSE` |
| Key usage | Digital signature and key encipherment |
| Extended key usage | TLS server authentication (`serverAuth`) |

Keep both PEM files under `%LOCALAPPDATA%\LLamaServerClient\certificates`, outside the repositories. The public `server.pem` goes to llama-server and serves as the client's explicit trust anchor. Only llama-server needs `server-key.pem`. The key is unencrypted for unattended startup. Restrict access to your account, use it only for local testing and never commit it.

Run this in PowerShell. The guard prevents overwriting an existing pair. For renewal, move the old pair aside first and update clients to trust the new public certificate.

```powershell
$openssl = 'C:\Program Files\Git\usr\bin\openssl.exe'
$certDir = Join-Path $env:LOCALAPPDATA 'LLamaServerClient\certificates'
New-Item -ItemType Directory -Path $certDir -Force | Out-Null

if ((Test-Path -LiteralPath "$certDir\server.pem") -or
    (Test-Path -LiteralPath "$certDir\server-key.pem")) {
    throw 'Certificate or key already exists. Verify the current pair or choose a new directory.'
}

& $openssl req -x509 -newkey rsa:2048 -sha256 -noenc -days 90 `
    -subj '/CN=llama-server local test' `
    -addext 'basicConstraints=critical,CA:FALSE' `
    -addext 'keyUsage=critical,digitalSignature,keyEncipherment' `
    -addext 'extendedKeyUsage=serverAuth' `
    -addext 'subjectAltName=DNS:localhost,IP:127.0.0.1,IP:::1' `
    -keyout "$certDir\server-key.pem" `
    -out "$certDir\server.pem"

if ($LASTEXITCODE -ne 0) {
    throw 'Certificate generation failed.'
}
```

Inspect the result in the same window. Check the dates, `CA:FALSE`, TLS server authentication and all three SAN entries. Both identity checks should report a match. OpenSSL may expand `::1` to `0:0:0:0:0:0:0:1`.

```powershell
& $openssl x509 -in "$certDir\server.pem" -noout `
    -subject -issuer -dates `
    -ext 'basicConstraints,subjectAltName,keyUsage,extendedKeyUsage' `
    -checkhost localhost -checkip 127.0.0.1
```

The [OpenSSL req reference](https://docs.openssl.org/3.2/man1/openssl-req/) describes the generation options. For the planned SDK connection, pass the public certificate to `ServerCertificateTrust.FromSelfSignedCertificate` as shown in [phase 0](server-start-00-https.md#connect-to-a-self-signed-endpoint).

## 3. Verify HTTPS without a model

In the first PowerShell window, launch the server in router mode on IPv4 loopback. Supply both PEM paths. An incomplete pair can select plain HTTP. If port `62888` is occupied, choose a free port and change it in every command below.

```powershell
$certDir = Join-Path $env:LOCALAPPDATA 'LLamaServerClient\certificates'
& 'C:\llama\llama-server.exe' `
    --host 127.0.0.1 --port 62888 `
    --ssl-cert-file "$certDir\server.pem" `
    --ssl-key-file "$certDir\server-key.pem" `
    --offline --no-webui
```

Once the listener is ready, open a second PowerShell window. Check the DNS and IP identities separately. Both health requests should return `{"status":"ok"}`. The health endpoint is public, so this check does not exercise API-key authentication.

```powershell
$certDir = Join-Path $env:LOCALAPPDATA 'LLamaServerClient\certificates'

curl.exe --ipv4 --noproxy '*' --cacert "$certDir\server.pem" `
    https://localhost:62888/health

curl.exe --noproxy '*' --cacert "$certDir\server.pem" `
    https://127.0.0.1:62888/health
```

Independently verify the TLS handshake in the second window. Look for `Verification: OK` and a negotiated TLS protocol version.

```powershell
$openssl = 'C:\Program Files\Git\usr\bin\openssl.exe'

'' | & $openssl s_client -connect 127.0.0.1:62888 `
    -servername localhost -verify_hostname localhost `
    -verify_return_error -CAfile "$certDir\server.pem" -brief
```

Use [curl's per-request trust option](https://curl.se/docs/sslcerts.html) and [OpenSSL's verification errors](https://docs.openssl.org/3.2/man1/openssl-s_client/) to diagnose failures. Keep certificate verification enabled and leave the Windows trust stores unchanged. Stop the test server with **Ctrl+C** in the first window.

## 4. Rebuild llama-server only if needed

If the installed binary passes step 3, you can use it for manual checks. To test the exact planned revision or replace a server that reports `the server is built without SSL support`, build a separate TLS-enabled executable.

At planning time, `D:\Repos\llama.cpp\build` and `build-none` both had `LLAMA_OPENSSL=ON` and `OPENSSL_INCLUDE_DIR=OPENSSL_INCLUDE_DIR-NOTFOUND`. Their generated projects lacked `CPPHTTPLIB_OPENSSL_SUPPORT`. The OpenSSL CLI bundled with Git is sufficient for the certificate commands. A native OpenSSL build also needs headers and libraries.

For a separate CPU-only build, run the following from Visual Studio Developer PowerShell. The checkout's BoringSSL option requires network access to fetch the dependency.

```powershell
Set-Location D:\Repos\llama.cpp

cmake -S . -B build-https -G "Visual Studio 18 2026" -A x64 `
    -DLLAMA_BUILD_SERVER=ON -DLLAMA_BUILD_BORINGSSL=ON `
    -DGGML_CUDA=OFF -DGGML_VULKAN=OFF

cmake --build build-https --config Release --target llama-server --parallel
```

Alternatively, install an x64 OpenSSL 3 development distribution and configure a fresh build directory with `-DLLAMA_OPENSSL=ON` and `-DOPENSSL_ROOT_DIR=<installation-directory>` in place of `-DLLAMA_BUILD_BORINGSSL=ON`. See [CMake FindOpenSSL](https://cmake.org/cmake/help/latest/module/FindOpenSSL.html).

Repeat step 3 with the new executable under `build-https\bin\Release`. For phase 6, also retain a separate, confirmed non-TLS build to check that supplying both PEM files causes startup to fail.

## 5. Prepare the live tests

For [phase 6](server-start-06-verification.md#1-add-an-opt-in-live-suite), choose a small, trusted local chat GGUF. A quantized 0.5B–3B model with at least 4096 context tokens is a reasonable starting point. Once the live suite is implemented, set these variables in the PowerShell session that runs the tests. Replace the sample paths with the verified server directory and model file.

```powershell
$env:LLAMA_SERVER_START_DIR = 'C:\llama'
$env:LLAMA_SERVER_START_MODEL = 'D:\Models\your-test-model.gguf'
```

Set `LLAMA_SERVER_START_PROJECTOR` only for the optional multimodal case. Leave `LLAMA_SERVER_ENDPOINT`, `LLAMA_SERVER_API_KEY` and existing profiles unchanged. The current endpoint-driven tests do not automatically trust the manual self-signed certificate.

## 6. Leave automated certificate setup to the tests

- [Phase 0](server-start-00-https.md#5-verification) will use [.NET CertificateRequest](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.x509certificates.certificaterequest.createselfsigned?view=net-10.0) and an in-process HTTPS listener. Tests will create temporary self-signed and private-CA-issued certificates, including expired, future-dated, mismatched and unsuitable certificates.
- Phase 6 will create test-owned temporary PEM files for real server launches and remove them after shutdown. The manual certificate directory is independent of the automated suite.
- No purchased certificate, permanent private CA, client certificate, PFX file, additional certificate NuGet package or system trust change is required.
