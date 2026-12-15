# À construire depuis la racine du projet : docker build -f deploiement/Dockerfile -t perrscale-serveur .
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props ./
COPY src/PerrScale.Core src/PerrScale.Core
COPY src/PerrScale.Server src/PerrScale.Server
RUN dotnet publish src/PerrScale.Server -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 5080/tcp 3478/udp
ENTRYPOINT ["dotnet", "PerrScale.Server.dll"]
