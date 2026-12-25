# LLamaServer.Client

[![NuGet](https://img.shields.io/nuget/v/LLamaServer.Client?logo=nuget&label=LLamaServer.Client)](https://www.nuget.org/packages/LLamaServer.Client/)
[![License](https://img.shields.io/badge/license-GNU%20GPLv3-brightgreen)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-net10.0-512BD4)](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

Use **llama-server** from a C# application to run local AI models, send chat
messages, and work with embeddings and search results. The library provides
model discovery, health checks, and explicit loading and unloading through
an asynchronous API.
Choose a single model or a router to work with several models installed on your computer.

- Manage **llama-server** and its models from C#, including startup and shutdown.
- Integrate chat and text embeddings with `Microsoft.Extensions.AI` interfaces.
- Generate multimodal embeddings and rerank text or image results with compatible models.

Requires **.NET 10**. Install the NuGet package in your application:

```powershell
dotnet add package LLamaServer.Client
```

Start with [getting started](docs/getting-started.md) to launch llama-server
and send your first message. Bring an installed native binary and a local
GGUF model; the library does not install binaries or download models.

## Documentation

### Server and models:
- [Start a server](docs/server-start.md)
- [Connect to an existing server](docs/connecting.md)
- [Manage models](docs/models.md)

### Chat:
- [Messages and streaming](docs/chat.md)
- [Tools, JSON, reasoning, and media](docs/advanced-chat.md)

### Integration and search:
- [Microsoft.Extensions.AI](docs/microsoft-extensions-ai.md)
- [Embeddings](docs/embeddings.md)
- [Reranking](docs/reranking.md)

### Help and maintenance:
- [Troubleshooting](docs/troubleshooting.md)
- [Contributing](docs/contributing.md)
- [Releasing](docs/releasing.md)

Managed startup supports Windows and Linux. Connections support Windows,
Linux, and macOS. See the guides for model requirements and platform limits.
