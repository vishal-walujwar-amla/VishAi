# Standalone Znode UpgradeKit host (Linux container). Build from this folder:  docker build -t znode-upgradekit .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /s
COPY src/ src/
RUN dotnet restore src/Znode.UpgradeKit.Host/Znode.UpgradeKit.Host.csproj
RUN dotnet publish src/Znode.UpgradeKit.Host/Znode.UpgradeKit.Host.csproj -c Release -o /app --no-restore -p:TargetFramework=net10.0

FROM mcr.microsoft.com/dotnet/aspnet:10.0
# ICU for culture-aware text, tzdata for the time zones of scheduled script jobs
RUN apt-get update && apt-get install -y --no-install-recommends libicu-dev tzdata && rm -rf /var/lib/apt/lists/*
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    ASPNETCORE_URLS=http://+:8080 \
    Hosting__BehindProxy=true
WORKDIR /app
COPY --from=build /app .
USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "Znode.UpgradeKit.Host.dll"]
