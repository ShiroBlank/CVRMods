# Build:  docker build -t social-extensions-server -f Server/Dockerfile .   (run from the SocialExtensions folder)
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Server/SocialExtensions.Server.csproj Server/
RUN dotnet restore Server/SocialExtensions.Server.csproj
COPY Server/ Server/
RUN dotnet publish Server/SocialExtensions.Server.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
# Database and images live in /data: mount a volume there.
ENV ASPNETCORE_URLS=http://+:8080 \
    SX__DataDir=/data \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
RUN mkdir /data && chown app:app /data
USER app
VOLUME /data
EXPOSE 8080
ENTRYPOINT ["dotnet", "SocialExtensions.Server.dll"]
