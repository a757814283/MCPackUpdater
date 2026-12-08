FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src

COPY src/McPack.Core/McPack.Core.csproj src/McPack.Core/
COPY src/McPack.ReleaseServer/McPack.ReleaseServer.csproj src/McPack.ReleaseServer/
RUN dotnet restore src/McPack.ReleaseServer/McPack.ReleaseServer.csproj

COPY src/McPack.Core/ src/McPack.Core/
COPY src/McPack.ReleaseServer/ src/McPack.ReleaseServer/
RUN dotnet publish src/McPack.ReleaseServer/McPack.ReleaseServer.csproj \
    --configuration Release \
    --no-restore \
    --output /app

FROM mcr.microsoft.com/dotnet/aspnet:9.0
WORKDIR /app

LABEL org.opencontainers.image.title="MCPackUpdater" \
      org.opencontainers.image.description="Self-hosted Minecraft modpack release manager and manifest server" \
      org.opencontainers.image.source="https://github.com/a757814283/MCPackUpdater" \
      org.opencontainers.image.licenses="MIT"

COPY --from=build /app .

ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true

EXPOSE 8080
ENTRYPOINT ["dotnet", "McPack.ReleaseServer.dll"]
