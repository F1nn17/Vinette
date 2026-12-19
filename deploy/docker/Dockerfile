# syntax=docker/dockerfile:1
# Build context: repository root.  docker build -f deploy/docker/Dockerfile .

# ---- Frontend: node + pnpm (via corepack) ----
FROM --platform=$BUILDPLATFORM node:24-alpine@sha256:0b019592717d952c939500c73f855a8441f7b6d0b9ad4b4cdcaf086c7de477c4 AS frontend
WORKDIR /src/frontend
ENV CI=true
COPY frontend/package.json frontend/pnpm-lock.yaml frontend/pnpm-workspace.yaml ./
RUN corepack enable && pnpm install --frozen-lockfile
COPY frontend/ ./
RUN pnpm build

# ---- Backend: dotnet sdk; cross-compiles for the target architecture ----
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0@sha256:2a660309f71c98a08ed4f643fa97af262918c1ceb692121c05b08ad9b5e36e01 AS backend
ARG TARGETARCH
WORKDIR /src
COPY backend/global.json backend/Directory.Build.props backend/Directory.Packages.props backend/Vinette.sln backend/
COPY backend/src/Vinette.Api/Vinette.Api.csproj backend/src/Vinette.Api/
COPY backend/src/Vinette.Core/Vinette.Core.csproj backend/src/Vinette.Core/
COPY backend/src/Vinette.Mail/Vinette.Mail.csproj backend/src/Vinette.Mail/
RUN case "$TARGETARCH" in amd64) echo x64 > /arch ;; arm64) echo arm64 > /arch ;; *) echo "unsupported arch $TARGETARCH" >&2; exit 1 ;; esac \
    && dotnet restore backend/src/Vinette.Api/Vinette.Api.csproj -a "$(cat /arch)"
COPY backend/src/ backend/src/
RUN dotnet publish backend/src/Vinette.Api/Vinette.Api.csproj \
      -c Release -a "$(cat /arch)" --no-restore --no-self-contained \
      -p:UseAppHost=false -o /app
COPY --from=frontend /src/frontend/dist /app/wwwroot
# Writable data directory for the non-root user (chiseled images have no shell to create it). /data/tmp is the temporary directory (TMPDIR):
# the image runs with a read-only root file system (docker run --read-only), where /tmp cannot be written, and the key store needs one.
RUN mkdir -p /data/keys /data/settings /data/attachments /data/scheduled /data/tmp

# ---- Runtime base: chiseled (distroless-style), non-root ----
FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled@sha256:a6fc620aae47a926d932f1e076c5f0e97028e39ae3619ddffb8bdc7570b163d4 AS runtime-base

# ---- Security patch for the C library (VIN-166) and the time zone data (VIN-258) ----
# Microsoft rebuilds the chiseled image only now and then, so it may carry a libc6 that Ubuntu has already fixed. This stage cuts the newest libc6
# from the Ubuntu archive with chisel (the tool Microsoft uses for the image) and notes its version in the package list the image scanners read.
# When the base image comes with the fixed libc6 itself, the stage changes nothing. chisel is checked against the checksum of its release.
# The chiseled base has no time zone data (/usr/share/zoneinfo), and without it a calendar event written in "Europe/Moscow" would be read as UTC (VIN-258):
# the same cut brings the zone files (the build stops if they are missing).
FROM --platform=$BUILDPLATFORM ubuntu:resolute@sha256:a8417def3fc37c2d8cf513fe69ef871d415a45a27847779fae461c5047710edd AS libc-patch
ARG BUILDARCH
ARG TARGETARCH
ARG CHISEL_VERSION=v1.5.1
ARG CHISEL_SHA384_AMD64=89612f46de83e850aae11fca26a32a22cc2964891f2cc538211b906787d2b83e4496fa203a5074e06a9932f1fbe84a73
ARG CHISEL_SHA384_ARM64=5beb26c4ce29741493e7481139742b1af1b087eab043d102313d9a5caaf665169678db4c980a62098376841220f15577
ADD https://github.com/canonical/chisel/releases/download/${CHISEL_VERSION}/chisel_${CHISEL_VERSION}_linux_${BUILDARCH}.tar.gz /tmp/chisel.tar.gz
COPY --from=runtime-base /var/lib/dpkg/status /tmp/status
RUN set -eu; \
    case "$BUILDARCH" in amd64) sum="$CHISEL_SHA384_AMD64" ;; arm64) sum="$CHISEL_SHA384_ARM64" ;; *) echo "unsupported arch $BUILDARCH" >&2; exit 1 ;; esac; \
    echo "$sum  /tmp/chisel.tar.gz" | sha384sum -c -; \
    apt-get update; apt-get install -y --no-install-recommends ca-certificates; \
    tar -xzf /tmp/chisel.tar.gz -C /usr/local/bin chisel; \
    mkdir -p /rootfs/var/lib/dpkg; \
    chisel cut --release ubuntu-26.04 --arch "$TARGETARCH" --root /rootfs libc6_libs libc6_config tzdata_zoneinfo; \
    test -f /rootfs/usr/share/zoneinfo/Europe/Moscow; \
    version="$(apt-cache policy libc6 | awk '/Candidate:/ {print $2}')"; \
    test -n "$version"; \
    awk -v v="$version" '/^Package: /{p=($2=="libc6")} p && /^Version: /{$0="Version: " v} {print}' /tmp/status > /rootfs/var/lib/dpkg/status; \
    grep -A2 "^Package: libc6$" /rootfs/var/lib/dpkg/status

# ---- Runtime ----
FROM runtime-base AS final
COPY --from=libc-patch /rootfs/ /
ARG VERSION=0.0.0-dev
ARG REVISION=unknown
LABEL org.opencontainers.image.title="Vinette" \
      org.opencontainers.image.description="Self-hosted web mail client" \
      org.opencontainers.image.source="https://github.com/F1nn17/vinette" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}"
WORKDIR /app
COPY --from=backend /app ./
# The license, the notices and the third-party licenses go with the image (Apache-2.0 section 4, SIL OFL for the font).
COPY LICENSE NOTICE THIRD-PARTY-LICENSES.md /app/
COPY licenses /app/licenses
COPY --from=backend --chown=1654:1654 /data /data
ENV ASPNETCORE_HTTP_PORTS=8080 \
    VINETTE_DataProtection__KeysPath=/data/keys \
    VINETTE_Settings__Path=/data/settings \
    VINETTE_Attachments__Path=/data/attachments \
    VINETTE_Scheduling__Path=/data/scheduled \
    TMPDIR=/data/tmp
USER 1654:1654
EXPOSE 8080
VOLUME /data
# No shell or curl in chiseled images: the app probes itself.
HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
  CMD ["dotnet", "/app/Vinette.Api.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "/app/Vinette.Api.dll"]
