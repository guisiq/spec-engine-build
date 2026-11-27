# Imagem do engine_script: SDK .NET 10 com cache NuGet pré-aquecido (o contêiner roda sem rede e com raiz somente leitura).
# Build: docker build -t evo-spec-sandbox:dotnet10 templates/orchestrator/sandbox ; fixe o digest resultante em manifest.json (sandboxImage).
FROM mcr.microsoft.com/dotnet/sdk@sha256:747cbade5bfd918a175ac32f8f1d931edec2c7d0d5397a3de72eaef1ac1f66d2
ENV HOME=/tmp \
    NUGET_PACKAGES=/opt/nuget/packages \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
RUN mkdir -p /opt/warm && cd /opt/warm \
 && printf 'System.Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { ok = true }));\n' > Program.cs \
 && HOME=/opt/warm dotnet run --file Program.cs \
 && cd / && rm -rf /opt/warm && mkdir -p /opt/nuget/packages
