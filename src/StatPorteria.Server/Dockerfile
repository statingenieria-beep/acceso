# Imagen del servidor de STAT Portería. Se construye desde la raíz del repositorio:
#   docker build -f src/StatPorteria.Server/Dockerfile -t stat-porteria-servidor .
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json ./
COPY src/StatPorteria.Core/StatPorteria.Core.csproj src/StatPorteria.Core/
COPY src/StatPorteria.Server/StatPorteria.Server.csproj src/StatPorteria.Server/
RUN dotnet restore src/StatPorteria.Server/StatPorteria.Server.csproj
COPY src/StatPorteria.Core/ src/StatPorteria.Core/
COPY src/StatPorteria.Server/ src/StatPorteria.Server/
RUN dotnet publish src/StatPorteria.Server/StatPorteria.Server.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# Programa de portería que los clientes descargan desde la web (la compilación lo deja en descargas/).
COPY descargas/ /app/descargas/
# Carpeta de datos del servidor (clave maestra). El volumen de Docker hereda este dueño.
RUN mkdir -p /datos && chown $APP_UID /datos
ENV ASPNETCORE_HTTP_PORTS=8080 \
    STAT_DATOS=/datos \
    STAT_DESCARGAS=/app/descargas \
    DOTNET_gcServer=0 \
    TZ=America/Bogota
EXPOSE 8080
# Usuario sin privilegios que trae la imagen oficial.
USER $APP_UID
ENTRYPOINT ["dotnet", "StatPorteria.Server.dll"]
