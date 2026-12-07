FROM mcr.microsoft.com/dotnet/sdk:10.0-noble-aot as build-env
ARG versionNumber=0.0.1
ARG appUid=1654
WORKDIR /src
COPY . .
RUN dotnet publish WalletServer/WalletServer.csproj -c Release -r linux-x64 -p:PublishAot=true -p:Version=${versionNumber} -o /api \
    && rm -f /api/*.dbg /api/*.pdb /api/*.xml \
    && mkdir -p /api/data \
    && chown -R ${appUid}:${appUid} /api

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble-chiseled as api
ARG appUid=1654
WORKDIR /backend/api
COPY --chown=${appUid}:${appUid} --from=build-env /api .
USER ${appUid}
EXPOSE 8080
ENTRYPOINT ["/backend/api/WalletServer"]
