# Stage 1: publish a self-contained build for the add-on's architecture.
FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
ARG BUILD_ARCH=amd64
WORKDIR /src
COPY Directory.Build.props ./
COPY src/MeralcoBill/MeralcoBill.csproj src/MeralcoBill/
RUN case "$BUILD_ARCH" in \
      amd64) echo linux-musl-x64 ;; \
      aarch64) echo linux-musl-arm64 ;; \
      *) echo "unsupported arch: $BUILD_ARCH" >&2; exit 1 ;; \
    esac > /rid \
 && dotnet restore src/MeralcoBill -r "$(cat /rid)"
COPY src/MeralcoBill/ src/MeralcoBill/
RUN dotnet publish src/MeralcoBill -c Release -r "$(cat /rid)" --self-contained --no-restore -o /out

# Stage 2: the Home Assistant base image (s6-overlay + bashio). Supervisor 2026.04+ no longer passes BUILD_FROM.
FROM ghcr.io/home-assistant/base:3.22
# chromium, xvfb, openbox and x11vnc only run while someone signs in; poppler-utils reads the bill PDF.
RUN apk add --no-cache \
      libstdc++ libgcc tzdata ca-certificates \
      chromium xvfb openbox x11vnc font-dejavu \
      poppler-utils
COPY --from=build /out /app
COPY rootfs /
RUN chmod a+x /app/MeralcoBill /etc/services.d/meralco_bill/run
