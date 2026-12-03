# Build:  docker build -t vishai .
# Run:    docker run -p 8080:8080 -v vishai-tmp:/data/tmp \
#           -e ConnectionStrings__SchedulerDb="..." vishai
#           then once: docker exec -it <container> dotnet ReportScheduler.dll admin provision --user admin
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Copy all source projects, including VishAi.Brain
COPY src/ src/
# Restore all referenced project dependencies
RUN dotnet restore src/ReportScheduler/ReportScheduler.csproj -r linux-x64 -p:PublishReadyToRun=true
# Publish the application
# ReadyToRun: precompiled, so the first requests after a start (every deployment) do not wait for the JIT
RUN dotnet publish src/ReportScheduler/ReportScheduler.csproj -c Release -r linux-x64 --self-contained false -p:PublishReadyToRun=true -o /app --no-restore
FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
# ICU + tzdata: the app uses culture formatting and Windows/IANA time-zone ids (the base image ships neither).
RUN apt-get update \
    && apt-get install -y --no-install-recommends tzdata \
         "$(apt-cache search --names-only '^libicu[0-9]+$' | awk '{print $1}' | sort | tail -1)" \
    && rm -rf /var/lib/apt/lists/*
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    Hosting__BehindProxy=true \
    Backup__TempPath=/data/tmp
# Large .bacpac files are staged here during direct export / staging backups: mount a volume with enough free space.
RUN mkdir -p /data/tmp && chown -R $APP_UID /data/tmp
VOLUME /data/tmp
COPY --from=build /app .
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "ReportScheduler.dll"]

