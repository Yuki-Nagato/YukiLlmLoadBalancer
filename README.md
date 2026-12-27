# YukiLlmLoadBalancer

An OpenAI-compatible gateway that spreads chat requests over several inference servers. It keeps every client on the same server, so that prompt caches stay useful, moves clients elsewhere when a server fails, and logs every request completely.

- `POST /v1/chat/completions`: forwarded to an upstream, streamed or not
- `GET /v1/models`: lists the configured models
- `/admin`: state of the upstreams and a searchable request log
- `/swagger`: API description, from which both endpoints can be called

Everything else is answered with 404.

## Getting started

Download the archive for your system from the [releases page](https://github.com/Yuki-Nagato/YukiLlmLoadBalancer/releases) and unpack it, or use [Docker](#docker). Add models to `LoadBalancer:Models` in [appsettings.json](./YukiLlmLoadBalancer/appsettings.json). All other settings are explained in that file.

```json
"Models": [
  {
    "Name": "qwen4-35b-a3b",
    "Upstreams": [
      {
        "Id": "gpu-a",
        "BaseUrl": "http://192.168.1.101:8000/v1",
        "ApiKey": "",
        "ModelId": "Qwen/Qwen4-35B-A3B"
      },
      {
        "Id": "openrouter",
        "BaseUrl": "https://openrouter.ai/api/v1",
        "ApiKey": "sk-or-xxx",
        "ModelId": "qwen/qwen4-35b-a3b",
        "Proxy": "http://user:password@127.0.0.1:7890"
      }
    ]
  }
]
```

- `Name` is what clients ask for (case-sensitive), `ModelId` is what the upstream calls the same model.
- `Id` has to be unique within a model and should stay the same, because it decides which clients an upstream gets.
- `Proxy` may be an `http` or `socks5` URL. Without it the upstream is reached directly; proxy settings of the system are ignored.

Then start `YukiLlmLoadBalancer` and open <http://localhost:5000/admin>. Other computers can only connect if the gateway listens on a public address, for example with `--urls http://*:8080`.

- The gateway uses `appsettings.json` in the current folder, or the one next to the executable if there is none. All data is stored in the folder `data` beside it.
- To upgrade, replace only the executable.
- Linux: OpenSSL and glibc 2.34 or newer are required, for example Ubuntu 22.04, Debian 12 or RHEL 9. Older systems can use Docker. System accounts without a home folder need the environment variable `DOTNET_BUNDLE_EXTRACT_BASE_DIR` with the path of a writable folder.
- macOS: the executable is not notarized, so it has to be unblocked once with `xattr -d com.apple.quarantine YukiLlmLoadBalancer`.

Changes to the file take effect immediately, except for `DatabasePath` and `NLog`. An invalid file is reported in the application log and the previous configuration stays active. Every setting can also be given as an environment variable, for example `LoadBalancer__Models__0__Upstreams__0__ApiKey`.

## Routing

The source IP, the `X-Forwarded-For` header, the `Authorization` header and the model are hashed to give each client its own order of upstreams. The first one that is available gets the request.

- **An upstream cannot be reached** (proxy, tunnel, TCP or TLS): nothing has been sent, so the next one is tried.
- **An upstream fails later**: the client gets the error, because repeating a request could run it twice.

In both cases the upstream is skipped for `CooldownSeconds`. Timeouts, broken answers and the status codes 401, 403, 429 and 5xx count as failures; other 4xx codes and clients that disconnect do not. If all upstreams of a model are cooling down, the gateway answers 503.

If several reverse proxies take turns in front of the gateway, the same client arrives from different source IPs and may change its upstream. nginx only passes the address of the client on if it is told to: `proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;`.

## Timeouts

Every phase has its own limit in `LoadBalancer:Timeouts` and its own duration in the request log. All limits are off by default. At least the three marked ones should be set: an upstream that accepts requests but never answers is otherwise not recognized as broken.

| Setting | Phase | Suggested |
| --- | --- | ---: |
| `DownstreamRequestBodySeconds` | Receiving the request body from the client | 60 |
| `ProxyConnectSeconds` | Connecting to the proxy | 5 |
| `ProxyTunnelSeconds` | Waiting for the proxy to reach the upstream | 10 |
| `UpstreamConnectSeconds` | Connecting to the upstream without a proxy, including DNS | 5 |
| `UpstreamTlsSeconds` | TLS handshake with the upstream | 10 |
| `UpstreamRequestSeconds` | Sending the request | 60 |
| **`UpstreamResponseHeadersSeconds`** | Waiting for the response headers. Without streaming this usually includes the whole generation. | 600 |
| **`UpstreamFirstContentSeconds`** | Waiting for the first content. Comments that only keep a stream alive do not count. | 120 |
| **`UpstreamStreamIdleSeconds`** | Longest gap between two pieces of content or comments | 60 |
| `DownstreamResponseSeconds` | Longest single write to the client | 60 |

## Access control

- `BearerTokens`: tokens that `/v1` accepts. The API is public while the list is empty.
- `Admin`: user name and password for `/admin`. The pages are public while both are empty.

**The admin pages show all conversations and the `Authorization` headers of all clients.** Setting only `BearerTokens` is therefore not enough, since anybody could read the tokens there.

## Logs

- **Requests** are stored in `data/request-log.db` (SQLite) with headers and bodies, both unabridged. A streamed answer is stored as one complete message. The response header `X-Request-Id` contains the ID of the entry. Streams only report token counts if the client asks for them with `stream_options.include_usage`.
- **Application messages** go to stderr and `data/logs/gateway.log`.

There is no limit for the size of a request, but a single JSON string must not exceed 166 million characters. A request takes up to eight times its size in memory.

## Docker

```shell
docker run -d -p 8080:8080 -e TZ=Asia/Shanghai -v ./appsettings.json:/app/appsettings.json:ro -v yuki-llm-data:/app/data ghcr.io/yuki-nagato/yuki-llm-load-balancer:1.0.0
```

The image is available for `amd64` and `arm64`. On a computer without internet access, first load it from the [releases page](https://github.com/Yuki-Nagato/YukiLlmLoadBalancer/releases) with `docker load -i`.

## Development

- `dotnet run --project YukiLlmLoadBalancer` starts the gateway at <http://localhost:5123>.
- `dotnet test` runs all tests against local mock servers.
- `appsettings.Development.json` is loaded in addition to `appsettings.json` when started with `dotnet run`. It is ignored by git and never deployed, which makes it the right place for real keys.
- The admin pages use Tailwind CSS 3 and have to work in Chrome 77. Run `npm install` once and `npm run css` after changing a page; the generated `wwwroot/admin.css` is part of the repository.
- `dotnet format` applies the code style.

These commands build a release: the executable for one system, the image as a file for one platform, and the image on ghcr.io for both.

```shell
dotnet publish YukiLlmLoadBalancer -r linux-x64 --self-contained -p:PublishSingleFile=true -p:ContinuousIntegrationBuild=true
docker buildx build -f YukiLlmLoadBalancer/Dockerfile --platform linux/amd64 -t ghcr.io/yuki-nagato/yuki-llm-load-balancer:1.0.0 -o type=docker,dest=docker-amd64.tar .
docker buildx build -f YukiLlmLoadBalancer/Dockerfile --platform linux/amd64,linux/arm64 -t ghcr.io/yuki-nagato/yuki-llm-load-balancer:1.0.0 --push .
```
