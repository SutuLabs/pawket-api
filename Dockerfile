FROM mcr.microsoft.com/dotnet/sdk:10.0-noble-aot as build-env
ARG versionNumber=0.0.1
WORKDIR /src
COPY . .
RUN dotnet publish WalletServer/WalletServer.csproj -c Release -r linux-x64 -p:PublishAot=true -p:Version=${versionNumber} -o /api \
    && rm -f /api/*.dbg /api/*.pdb /api/*.xml \
    && mkdir -p /api/data \
    && chown -R 1654:1654 /api

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0-noble-chiseled as api
WORKDIR /backend/api
COPY --chown=1654:1654 --from=build-env /api .
USER 1654
EXPOSE 8080
ENTRYPOINT ["/backend/api/WalletServer"]
