FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY price-deal-tracker.csproj .
RUN dotnet restore
COPY . .
RUN dotnet publish -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:9.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://0.0.0.0:10000
EXPOSE 10000
ENTRYPOINT ["dotnet", "price-deal-tracker.dll"]
