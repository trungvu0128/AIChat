# Stage 1: Build & publish MediaAudioService (.NET 10)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY AIChat.Core/AIChat.Core.csproj AIChat.Core/
COPY AIChat.ServiceDefaults/AIChat.ServiceDefaults.csproj AIChat.ServiceDefaults/
COPY services/MediaAudioService/MediaAudioService.csproj services/MediaAudioService/
RUN dotnet restore services/MediaAudioService/MediaAudioService.csproj
COPY AIChat.Core/ AIChat.Core/
COPY AIChat.ServiceDefaults/ AIChat.ServiceDefaults/
COPY services/MediaAudioService/ services/MediaAudioService/
RUN dotnet publish services/MediaAudioService/MediaAudioService.csproj -c Release -o /app/publish --no-restore

# Stage 2: Isolated runtime with yt-dlp + deno + bgutil POT plugin
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

RUN apt-get update && apt-get install -y --no-install-recommends \
      ca-certificates curl ffmpeg unzip \
    && arch="$(uname -m)" \
    && if [ "$arch" = "aarch64" ]; then \
         yt_bin="yt-dlp_linux_aarch64"; deno_zip="deno-aarch64-unknown-linux-gnu.zip"; \
       else \
         yt_bin="yt-dlp_linux"; deno_zip="deno-x86_64-unknown-linux-gnu.zip"; \
       fi \
    && curl -fsSL "https://github.com/yt-dlp/yt-dlp/releases/latest/download/${yt_bin}" -o /usr/local/bin/yt-dlp \
    && chmod a+rx /usr/local/bin/yt-dlp \
    && curl -fsSL "https://github.com/denoland/deno/releases/latest/download/${deno_zip}" -o /tmp/deno.zip \
    && unzip -q /tmp/deno.zip -d /usr/local/bin \
    && chmod a+rx /usr/local/bin/deno \
    && mkdir -p /etc/yt-dlp/plugins \
    && curl -fsSL "https://github.com/Brainicism/bgutil-ytdlp-pot-provider/releases/latest/download/bgutil-ytdlp-pot-provider.zip" \
         -o /etc/yt-dlp/plugins/bgutil-ytdlp-pot-provider.zip \
    && chmod -R a+rX /etc/yt-dlp \
    && rm -rf /tmp/deno.zip /var/lib/apt/lists/*

COPY --from=build /app/publish ./

ENV ASPNETCORE_URLS=http://+:5080 \
    AICHAT_TRUST_PROXY_HEADERS=true \
    DENO_DIR=/tmp/deno

EXPOSE 5080
USER app

ENTRYPOINT ["dotnet", "MediaAudioService.dll"]
