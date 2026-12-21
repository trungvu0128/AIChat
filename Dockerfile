# Stage 1: Build React/Vite frontend (Studio + Widget + Embed Demo)
FROM node:22-alpine AS web-build
WORKDIR /src/AIChat.Web
COPY AIChat.Web/package.json AIChat.Web/package-lock.json ./
RUN npm ci
COPY AIChat.Web/ ./
RUN npm run build

# Stage 2: Build & publish .NET 10 backend
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS api-build
WORKDIR /src
COPY AIChat.Core/AIChat.Core.csproj AIChat.Core/
COPY AIChat.ServiceDefaults/AIChat.ServiceDefaults.csproj AIChat.ServiceDefaults/
COPY AIChat/AIChat.csproj AIChat/
RUN dotnet restore AIChat/AIChat.csproj
COPY AIChat.Core/ AIChat.Core/
COPY AIChat.ServiceDefaults/ AIChat.ServiceDefaults/
COPY AIChat/ AIChat/
RUN dotnet publish AIChat/AIChat.csproj -c Release -o /app/publish --no-restore

# Stage 3: Lean runtime image serving both API and static frontend on port 5074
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

COPY --from=api-build /app/publish ./
COPY --from=web-build /src/AIChat.Web/dist ./wwwroot

ENV ASPNETCORE_URLS=http://+:5074 \
    AICHAT_SERVE_STATIC=true \
    AICHAT_TRUST_PROXY_HEADERS=true \
    DENO_DIR=/tmp/deno

EXPOSE 5074
USER app

ENTRYPOINT ["dotnet", "AIChat.dll"]
