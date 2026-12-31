# Build stage
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY ["src/WorkPulse.Server/WorkPulse.Server.csproj", "src/WorkPulse.Server/"]
RUN dotnet restore "src/WorkPulse.Server/WorkPulse.Server.csproj"
COPY . .
WORKDIR "/src/src/WorkPulse.Server"
RUN dotnet build "WorkPulse.Server.csproj" -c Release -o /app/build

# Publish stage
FROM build AS publish
RUN dotnet publish "WorkPulse.Server.csproj" -c Release -o /app/publish

# Runtime stage
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS runtime
WORKDIR /app
# Versi image yang sedang jalan, untuk endpoint Check-for-updates server:
# diisi build-arg WORKPULSE_IMAGE_VERSION oleh workflow Docker
# (default "dev" = build lokal tanpa build-arg).
ARG WORKPULSE_IMAGE_VERSION=dev
ENV WORKPULSE_IMAGE_VERSION=${WORKPULSE_IMAGE_VERSION}
# Port deploy server adalah 5199 (HTTP) — sama dengan ASPNETCORE_URLS di
# bawah dan di compose; 8080 tidak lagi dipakai di mana pun.
EXPOSE 5199

# curl untuk HEALTHCHECK — image runtime aspnet:10.0 tidak membawa curl/wget.
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*

# User non-root
RUN groupadd -r workpulse && useradd -r -g workpulse workpulse
# /app harus bisa ditulis user workpulse: TokenStore menulis tokens.json
# secara atomik lewat file sementara di direktori yang sama (Fase 3.2);
# tanpa ini issue/rotate/revoke 500 UnauthorizedAccessException (/app
# root-owned). /app adalah image layer (ephemeral) — hanya tokens.json
# yang di-mount yang bertahan.
RUN chown workpulse:workpulse /app
# JANGAN pakai `USER workpulse` di sini: entrypoint.sh jalan sebagai root
# dulu untuk menyiapkan folder bind-mount (daemon Docker membuat sumber
# bind-mount yang belum ada sebagai root:root), lalu drop ke user
# workpulse sendiri dengan runuser sebelum menjalankan server.

# --chown: file publish (termasuk wwwroot) harus bisa dibaca user workpulse;
# tanpa ini file statis 640 root:root tidak terbaca -> HTTP 500 (24 Des 2026).
COPY --from=publish --chown=workpulse:workpulse /app/publish .
COPY entrypoint.sh /entrypoint.sh
RUN chmod +x /entrypoint.sh
# Default = port deploy 5199; compose mengeset nilai yang sama secara eksplisit.
ENV ASPNETCORE_URLS=http://+:5199
ENV WORKPULSE_DATA_ROOT=/data
VOLUME /data

# HEALTHCHECK (Fase 4.2, R-S2): /health harus 200.
# Catatan: Docker TIDAK me-restart container yang tidak sehat secara
# otomatis — status sehat/tidak sehat hanya untuk visibilitas
# (docker ps / docker inspect); restart saat proses mati ditangani
# `restart: unless-stopped` di compose. start-period 20 dtk: server
# membangun ulang read-model SQLite dari JSONL saat startup.
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD curl --fail --silent http://127.0.0.1:5199/health || exit 1

ENTRYPOINT ["/entrypoint.sh"]
