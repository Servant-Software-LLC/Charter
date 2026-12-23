# The Charter review relay (Charter #279). Build from the REPOSITORY ROOT:
#   docker build -f src/Charter.Relay/Dockerfile -t charter-relay .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/Charter.Tunnel/ src/Charter.Tunnel/
COPY src/Charter.Relay/ src/Charter.Relay/
RUN dotnet publish src/Charter.Relay/Charter.Relay.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app ./
# The image's unprivileged user (uid 1654). The mounted /data must be writable by it.
USER app
ENV ASPNETCORE_URLS=http://+:8080 \
    Relay__DataDir=/data
EXPOSE 8080
VOLUME /data
ENTRYPOINT ["dotnet", "Charter.Relay.dll"]
