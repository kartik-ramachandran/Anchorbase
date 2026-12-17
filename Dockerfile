# The app on its own. `docker compose up -d` builds this and starts it with PostgreSQL.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Anchorbase.Api/Anchorbase.Api.csproj src/Anchorbase.Api/
RUN dotnet restore src/Anchorbase.Api
COPY src/Anchorbase.Api src/Anchorbase.Api
RUN dotnet publish src/Anchorbase.Api -c Release -o /app --no-restore -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
# Files, and emails when there is no SMTP server, are kept here.
RUN mkdir -p /data/files /data/outbox && chown -R $APP_UID /data
VOLUME /data
ENV ASPNETCORE_HTTP_PORTS=8080 \
    Anchorbase__StorageRoot=/data/files \
    Anchorbase__Smtp__OutboxFolder=/data/outbox
EXPOSE 8080 9092
USER $APP_UID
ENTRYPOINT ["dotnet", "Anchorbase.Api.dll"]
