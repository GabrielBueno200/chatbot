FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS base
WORKDIR /app
EXPOSE 8080

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY ["src/Chatbot.WebAPI/Chatbot.WebAPI.csproj", "src/Chatbot.WebAPI/"]
COPY ["src/Chatbot.Infrastructure/Chatbot.Infrastructure.csproj", "src/Chatbot.Infrastructure/"]
COPY ["src/Chatbot.Application/Chatbot.Application.csproj", "src/Chatbot.Application/"]
COPY ["src/Chatbot.Domain/Chatbot.Domain.csproj", "src/Chatbot.Domain/"]
RUN dotnet restore "src/Chatbot.WebAPI/Chatbot.WebAPI.csproj"
COPY . .
WORKDIR "/src/src/Chatbot.WebAPI"
RUN dotnet build "Chatbot.WebAPI.csproj" -c Release -o /app/build

FROM build AS publish
RUN dotnet publish "Chatbot.WebAPI.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "Chatbot.WebAPI.dll"]
