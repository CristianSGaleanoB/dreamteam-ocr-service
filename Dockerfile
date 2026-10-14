# syntax=docker/dockerfile:1
# Specifies the Dockerfile syntax version to use
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
# Uses the .NET 10 SDK image to build the application and names this stage "build"
WORKDIR /src
# Sets /src as the working directory inside the container

# Copy build configuration and project files first to maximize layer caching
COPY global.json Directory.Build.props Directory.Packages.props ./
# Copies the .NET SDK and shared build configuration files
COPY src/OcrService.Domain/OcrService.Domain.csproj src/OcrService.Domain/
# Copies the Domain project file
COPY src/OcrService.Application/OcrService.Application.csproj src/OcrService.Application/
# Copies the Application project file
COPY src/OcrService.Infrastructure/OcrService.Infrastructure.csproj src/OcrService.Infrastructure/
# Copies the Infrastructure project file
COPY src/OcrService.Api/OcrService.Api.csproj src/OcrService.Api/
# Copies the API project file
RUN dotnet restore src/OcrService.Api/OcrService.Api.csproj
# Restores NuGet dependencies for the API project and its referenced projects

COPY src/ src/
# Copies the complete source code into the container
RUN dotnet publish src/OcrService.Api/OcrService.Api.csproj \
    -c Release -o /app/publish --no-restore /p:UseAppHost=false

# Defines the final stage for running the application
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
# Uses the lightweight ASP.NET Core 10 runtime image without the full SDK
WORKDIR /app
# Sets /app as the working directory
COPY --from=build /app/publish .
# Copies the published application from the build stage
USER $APP_UID
# Runs the application using the non-root user defined by the image
EXPOSE 8080
# Documents port 8080 as the container's application port
ENTRYPOINT ["dotnet", "OcrService.Api.dll"]
# Starts the API by running its main assembly with dotnet