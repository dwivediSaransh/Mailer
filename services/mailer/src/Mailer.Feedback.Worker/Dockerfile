# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:11.0.101 AS build
WORKDIR /src

COPY global.json Directory.Build.props Directory.Packages.props Mailer.sln ./
COPY src/Mailer.Domain/Mailer.Domain.csproj src/Mailer.Domain/
COPY src/Mailer.Contracts/Mailer.Contracts.csproj src/Mailer.Contracts/
COPY src/Mailer.Ports/Mailer.Ports.csproj src/Mailer.Ports/
COPY src/Mailer.Application/Mailer.Application.csproj src/Mailer.Application/
COPY src/Mailer.Infrastructure/Mailer.Infrastructure.csproj src/Mailer.Infrastructure/
COPY src/Mailer.Persistence.PostgreSql/Mailer.Persistence.PostgreSql.csproj src/Mailer.Persistence.PostgreSql/
COPY src/Mailer.Transport.Ses/Mailer.Transport.Ses.csproj src/Mailer.Transport.Ses/
COPY src/Mailer.Feedback.Worker/Mailer.Feedback.Worker.csproj src/Mailer.Feedback.Worker/

RUN dotnet restore src/Mailer.Feedback.Worker/Mailer.Feedback.Worker.csproj

COPY src/Mailer.Domain/ src/Mailer.Domain/
COPY src/Mailer.Contracts/ src/Mailer.Contracts/
COPY src/Mailer.Ports/ src/Mailer.Ports/
COPY src/Mailer.Application/ src/Mailer.Application/
COPY src/Mailer.Infrastructure/ src/Mailer.Infrastructure/
COPY src/Mailer.Persistence.PostgreSql/ src/Mailer.Persistence.PostgreSql/
COPY src/Mailer.Transport.Ses/ src/Mailer.Transport.Ses/
COPY src/Mailer.Feedback.Worker/ src/Mailer.Feedback.Worker/

RUN dotnet publish src/Mailer.Feedback.Worker/Mailer.Feedback.Worker.csproj \
    -c Release \
    -o /app/publish \
    --no-restore \
    /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/runtime:11.0.1 AS final
WORKDIR /app

ENV DOTNET_EnableDiagnostics=0 \
    COMPlus_EnableDiagnostics=0 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

COPY --from=build /app/publish ./

USER app

ENTRYPOINT ["dotnet", "Mailer.Feedback.Worker.dll"]
