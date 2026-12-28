FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore first so code-only changes reuse the cached package layer.
COPY CandidateSearch.Api/CandidateSearch.Api.csproj CandidateSearch.Api/
RUN dotnet restore CandidateSearch.Api/CandidateSearch.Api.csproj

COPY CandidateSearch.Api/ CandidateSearch.Api/
RUN dotnet publish CandidateSearch.Api/CandidateSearch.Api.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "CandidateSearch.Api.dll"]
