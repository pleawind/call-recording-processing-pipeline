# One image for the worker, the API and the CLI; docker-compose.yml picks the program per service.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY CallPipeline.slnx ./
COPY src/ src/
RUN dotnet publish src/CallPipeline.Worker -c Release -o /app/worker \
 && dotnet publish src/CallPipeline.Api -c Release -o /app/api \
 && dotnet publish src/CallPipeline.Cli -c Release -o /app/cli

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app

# Npgsql loads the Kerberos (GSSAPI) library at connect time; without it every container logs an error.
RUN apt-get update && apt-get install -y --no-install-recommends libgssapi-krb5-2 \
 && rm -rf /var/lib/apt/lists/*

COPY --from=build /app .
USER $APP_UID
