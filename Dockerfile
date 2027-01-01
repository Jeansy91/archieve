# syntax=docker/dockerfile:1

FROM --platform=$BUILDPLATFORM node:22-alpine AS web
WORKDIR /src
COPY web/package.json web/package-lock.json ./
RUN npm ci
COPY web .
RUN npm run build

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS server
WORKDIR /src
COPY server/Directory.Build.props ./
COPY server/Archieve.Server/Archieve.Server.csproj Archieve.Server/
RUN dotnet restore Archieve.Server
COPY server/Archieve.Server Archieve.Server
RUN dotnet publish Archieve.Server --no-restore -c Release -o /app -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine
WORKDIR /app
COPY --from=server /app .
COPY --from=web /src/dist wwwroot
ENV ARCHIEVE_DATA=/data ARCHIEVE_GAMES=/games ARCHIEVE_MORE_GAMES=/more-games
RUN mkdir /data && chown $APP_UID:$APP_UID /data
VOLUME /data
EXPOSE 8080
USER $APP_UID
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s \
  CMD ["dotnet", "Archieve.Server.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "Archieve.Server.dll"]
