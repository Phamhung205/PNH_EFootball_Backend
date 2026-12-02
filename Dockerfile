# ---- Build stage ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy toàn bộ mã nguồn vào thư mục làm việc hiện tại
COPY . .

# Khôi phục và build publish trực tiếp
RUN dotnet restore Appwebbongda.csproj
RUN dotnet publish Appwebbongda.csproj -c Release -o /app/publish

# ---- Runtime stage ----
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_HTTP_PORTS=8080

# ---- TIET KIEM RAM (container 256 MB) ----
# Workstation GC, tat GC nen (bot 1 luong + bo dem), gen0 toi da 16 MB (gia tri HEX)
ENV DOTNET_gcServer=0
ENV DOTNET_gcConcurrent=0
ENV DOTNET_GCgen0MaxBudget=1000000
ENV DOTNET_GCConserveMemory=7
ENV DOTNET_TieredPGO=0
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
ENV MALLOC_ARENA_MAX=2
EXPOSE 8080

ENTRYPOINT ["dotnet", "Appwebbongda.dll"]