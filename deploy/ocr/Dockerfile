# syntax=docker/dockerfile:1
# Elocaro OCR sidecar: small ASP.NET Core API (src/Elocaro.Ocr) around RapidOCR (PP-OCRv5 through ONNX Runtime) that reads meter photos.
# Only started with the compose profile "ocr" (COMPOSE_PROFILES=ocr). Build context: repository root (docker build -f deploy/ocr/Dockerfile .)

# ---------- Build ----------
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /quelle
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig BannedSymbols.txt ./
COPY src/Elocaro.Ocr/Elocaro.Ocr.csproj src/Elocaro.Ocr/
ARG TARGETARCH
RUN case "$TARGETARCH" in arm64) echo linux-arm64 ;; *) echo linux-x64 ;; esac > /tmp/rid \
 && dotnet restore src/Elocaro.Ocr/Elocaro.Ocr.csproj -r "$(cat /tmp/rid)"
COPY src/Elocaro.Ocr/ src/Elocaro.Ocr/
ARG VERSION=0.0.0-dev
RUN dotnet publish src/Elocaro.Ocr/Elocaro.Ocr.csproj -c Release -o /app \
      -r "$(cat /tmp/rid)" --self-contained false /p:UseAppHost=false /p:DebugType=none /p:Version="$VERSION" /p:InformationalVersion="$VERSION"

# ---------- Runtime ----------
# Not the chiseled image of the app: ONNX Runtime crashes (segmentation fault) while loading in it, in the regular Ubuntu image it runs.
# The service runs as non-root, without capabilities, with a read-only file system, and is reachable only on the internal network.
FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute
WORKDIR /app
COPY --from=build /app .

ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_gcServer=0

EXPOSE 8080
USER $APP_UID

HEALTHCHECK --interval=30s --timeout=6s --start-period=20s --retries=3 \
    CMD ["dotnet", "Elocaro.Ocr.dll", "healthcheck"]

ENTRYPOINT ["dotnet", "Elocaro.Ocr.dll"]
