FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY HikCentralMock/HikCentralMock.csproj HikCentralMock/
RUN dotnet restore HikCentralMock/HikCentralMock.csproj -p:NuGetAuditMode=all
COPY HikCentralMock/*.cs HikCentralMock/
COPY HikCentralMock/Seeds/ HikCentralMock/Seeds/
RUN dotnet publish HikCentralMock/HikCentralMock.csproj -c Release --no-restore -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out ./
RUN mkdir /data && chown $APP_UID /data
USER $APP_UID
EXPOSE 8443
ENTRYPOINT ["dotnet", "HikCentralMock.dll"]
