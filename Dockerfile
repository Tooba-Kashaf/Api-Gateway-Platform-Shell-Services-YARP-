# Single parameterized Dockerfile for every service in the solution.
# Pick the project via the PROJECT build arg (see docker-compose.yml).
ARG PROJECT

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
ARG PROJECT
WORKDIR /src
COPY . .
RUN dotnet restore "src/${PROJECT}/${PROJECT}.csproj"
RUN dotnet publish "src/${PROJECT}/${PROJECT}.csproj" -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS run
ARG PROJECT
WORKDIR /app
COPY --from=build /app .
ENV APP_DLL=${PROJECT}.dll
ENTRYPOINT ["sh", "-c", "dotnet $APP_DLL"]
