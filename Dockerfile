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
COPY AIChat/AIChat.csproj AIChat/
RUN dotnet restore AIChat/AIChat.csproj
COPY AIChat.Core/ AIChat.Core/
COPY AIChat/ AIChat/
RUN dotnet publish AIChat/AIChat.csproj -c Release -o /app/publish --no-restore

# Stage 3: Lean runtime image serving both API and static frontend on port 5074
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=api-build /app/publish ./
COPY --from=web-build /src/AIChat.Web/dist ./wwwroot

ENV ASPNETCORE_URLS=http://+:5074 \
    AICHAT_SERVE_STATIC=true \
    AICHAT_TRUST_PROXY_HEADERS=true

EXPOSE 5074
USER app

ENTRYPOINT ["dotnet", "AIChat.dll"]
