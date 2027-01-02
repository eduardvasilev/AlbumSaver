#See https://aka.ms/customizecontainer to learn how to customize your debug container and how Visual Studio uses this Dockerfile to build your images for faster debugging.

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS base
ARG TARGETARCH
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:5000
# Keep the managed heap small on memory-constrained hosts.
ENV DOTNET_gcServer=0
ENV DOTNET_GCConserveMemory=5

# yt-dlp needs a JavaScript runtime to solve YouTube challenges. Use QuickJS instead of Deno.
RUN apt-get update && \
    apt-get install -y --no-install-recommends python3 python3-pip ffmpeg curl ca-certificates && \
    case "${TARGETARCH:-amd64}" in \
        amd64) qjs_arch=x86_64; qjs_sha256=a3ccc5e977de30b9441a9100fa07479f2e307330d9df6cd62dec0ea7e14393cb ;; \
        arm64) qjs_arch=aarch64; qjs_sha256=c2169b136a273bd2663285eced4f6a192ed2d1786bc29e3e24b723dbd4ddbf12 ;; \
        arm) qjs_arch=armv7; qjs_sha256=92ca8bf59fdead7818d549fbe239b79270bd243c60ca662a089cb2e4a32165a0 ;; \
        riscv64) qjs_arch=riscv64; qjs_sha256=18ed4e496acadfd169571fcec1d097b5c8819371eff3b87b906f94192a7dda80 ;; \
        *) echo "Unsupported architecture: ${TARGETARCH}" >&2; exit 1 ;; \
    esac && \
    curl -fsSL -o /usr/local/bin/qjs "https://github.com/quickjs-ng/quickjs/releases/download/v0.19.0/qjs-linux-${qjs_arch}" && \
    echo "${qjs_sha256}  /usr/local/bin/qjs" | sha256sum -c - && \
    chmod +x /usr/local/bin/qjs && \
    pip3 install --break-system-packages -U --pre "yt-dlp[default]" && \
    rm -rf /var/lib/apt/lists/*

EXPOSE 8080

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY ["YTMusicDownloader.WebApi/YTMusicDownloader.WebApi.csproj", "YTMusicDownloader.WebApi/"]
RUN dotnet restore "YTMusicDownloader.WebApi/YTMusicDownloader.WebApi.csproj"
COPY . . 
WORKDIR "/src/YTMusicDownloader.WebApi"
RUN dotnet build "YTMusicDownloader.WebApi.csproj" -c Release -o /app/build

FROM build AS publish
RUN dotnet publish "YTMusicDownloader.WebApi.csproj" -c Release -o /app/publish /p:UseAppHost=false

# Здесь мы root и можем безопасно делать chmod
FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .


ENTRYPOINT ["dotnet", "YTMusicDownloader.WebApi.dll"]
