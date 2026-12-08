# Development-only fallback for environments where the nginx/aspnet runtime
# images cannot be pulled. Uses the locally available .NET SDK 10 image and
# retargets the backend to net10.0 for this container only.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
ARG TFM=net10.0

COPY src/McPack.Core/McPack.Core.csproj src/McPack.Core/
COPY src/McPack.ReleaseServer/McPack.ReleaseServer.csproj src/McPack.ReleaseServer/
RUN dotnet restore src/McPack.ReleaseServer/McPack.ReleaseServer.csproj -p:McPackTargetFramework=$TFM

COPY src/McPack.Core/ src/McPack.Core/
COPY src/McPack.ReleaseServer/ src/McPack.ReleaseServer/
RUN dotnet publish src/McPack.ReleaseServer/McPack.ReleaseServer.csproj \
    --configuration Release \
    --no-restore \
    -p:McPackTargetFramework=$TFM \
    --output /app

FROM mcr.microsoft.com/dotnet/sdk:10.0
WORKDIR /app
COPY --from=build /app .

ENV ASPNETCORE_URLS=http://0.0.0.0:8080 \
    DOTNET_RUNNING_IN_CONTAINER=true

EXPOSE 8080
ENTRYPOINT ["dotnet", "McPack.ReleaseServer.dll"]
