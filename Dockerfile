FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json ./
COPY src/IW4MAdmin.Store/IW4MAdmin.Store.csproj src/IW4MAdmin.Store/Tailwind.targets src/IW4MAdmin.Store/
RUN dotnet restore src/IW4MAdmin.Store
COPY src src
RUN dotnet publish src/IW4MAdmin.Store -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
RUN mkdir /data && chown app:app /data
USER app
# uploads are buffered on disk, not in /tmp, which may be memory
ENV ASPNETCORE_HTTP_PORTS=5002 Store__DataPath=/data ASPNETCORE_TEMP=/data/incoming
VOLUME /data
EXPOSE 5002
ENTRYPOINT ["dotnet", "IW4MAdmin.Store.dll"]
