# Base images are pinned by tag and digest. Keep the SDK tag aligned with global.json
# and the runtime tag aligned with that SDK's bundled ASP.NET Core runtime.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405@sha256:1c547a334138af68cb39bc40ac7cb312d805818994691ac7bd4548340947a0fa AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /source

# global.json enforces the exact SDK (rollForward disabled) inside the build stage too.
COPY global.json ./
COPY src/FileSentry.Api/FileSentry.Api.csproj src/FileSentry.Api/
RUN dotnet restore src/FileSentry.Api/FileSentry.Api.csproj

COPY src/FileSentry.Api/ src/FileSentry.Api/
RUN dotnet publish src/FileSentry.Api/FileSentry.Api.csproj \
    --configuration $BUILD_CONFIGURATION \
    --no-restore \
    --output /app/publish \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4 AS final
WORKDIR /app

# Ubuntu security fixes can be published before Microsoft rebuilds the pinned base image,
# so pending OS updates are applied at build time.
RUN apt-get update \
    && apt-get upgrade --yes --no-install-recommends \
    && apt-get install --yes --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p \
        /var/lib/filesentry/temp \
        /var/lib/filesentry/quarantine \
        /var/lib/filesentry/clean \
    && chown -R $APP_UID:$APP_UID /app /var/lib/filesentry \
    && chmod 700 \
        /var/lib/filesentry \
        /var/lib/filesentry/temp \
        /var/lib/filesentry/quarantine \
        /var/lib/filesentry/clean

COPY --from=build --chown=$APP_UID:$APP_UID /app/publish .

USER $APP_UID
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080

HEALTHCHECK --interval=10s --timeout=5s --start-period=10s --retries=5 \
    CMD ["curl", "--fail", "--silent", "--show-error", "--max-time", "4", "http://127.0.0.1:8080/health/live"]

ENTRYPOINT ["dotnet", "FileSentry.Api.dll"]
