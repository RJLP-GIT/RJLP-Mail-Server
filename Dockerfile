FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY src/RJLP.MailServer/ .
RUN dotnet publish RJLP.MailServer.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:9.0
RUN apt-get update && apt-get install -y --no-install-recommends libsqlite3-0 && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
# Mount a volume at /data holding rjlp-mail-server.json (with "DataDirectory": "/data").
RUN mkdir /data && chown $APP_UID /data
USER $APP_UID
VOLUME /data
# 8443 is the web administration page. Inside a container set "Admin": { "Address": "0.0.0.0" } and
# publish it to the host's loopback only: -p 127.0.0.1:8443:8443
# 80 is only used to answer Let's Encrypt challenges.
EXPOSE 25 80 110 143 443 587 993 995 8443 8460
ENTRYPOINT ["dotnet", "rjlp-mail-server.dll", "--config", "/data/rjlp-mail-server.json"]
