ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:10.0-alpine@sha256:cc02b814237a76c4735fb6eeee87181597b5e56f2ce458a435e527674d91f4d7
ARG ASPNET_IMAGE=mcr.microsoft.com/dotnet/aspnet:10.0-noble@sha256:446dbac5f41166b69462c29c109999b5bfc893993c4fe112cfe4a25e953272c5
ARG VAD_BUILD_IMAGE=debian:bookworm-slim@sha256:e67eeead736ff7bbe258ef088bff683635c561b1fcfefad0806c1df4ab49ce0e

FROM ${SDK_IMAGE} AS publish
WORKDIR /src
COPY src/InterSim.Ml/InterSim.Ml.csproj src/InterSim.Ml/packages.lock.json src/InterSim.Ml/
RUN dotnet restore src/InterSim.Ml/InterSim.Ml.csproj --locked-mode
COPY src/InterSim.Ml/ src/InterSim.Ml/
COPY *_input.schema.json *_output.schema.json ./
COPY app/question_generation/catalog.json app/question_generation/
RUN dotnet publish src/InterSim.Ml/InterSim.Ml.csproj -c Release --no-restore -p:UseAppHost=false -o /output

FROM ${VAD_BUILD_IMAGE} AS vad
RUN apt-get -o Acquire::Retries=3 update \
    && apt-get install -y --no-install-recommends gcc libc6-dev ca-certificates curl \
    && rm -rf /var/lib/apt/lists/*
COPY scripts/build-vad.sh /usr/local/bin/build-vad
RUN sh /usr/local/bin/build-vad /native

FROM ${ASPNET_IMAGE} AS runtime
WORKDIR /app
RUN apt-get -o Acquire::Retries=3 update \
    && apt-get install -y --no-install-recommends ffmpeg curl \
    && rm -rf /var/lib/apt/lists/*
RUN install -d -o 1000 -g 1000 -m 700 /var/lib/intersim/question-generation
COPY --from=publish /output/ /app/
COPY --from=vad /native/ /app/
ENV ASPNETCORE_HTTP_PORTS=8001 \
    DOTNET_NOLOGO=1
USER 1000:1000
EXPOSE 8001
STOPSIGNAL SIGTERM
HEALTHCHECK --interval=15s --timeout=5s --start-period=10s --retries=3 \
    CMD ["curl", "--fail", "--silent", "--max-time", "3", "http://127.0.0.1:8001/health/ready"]
ENTRYPOINT ["dotnet", "InterSim.Ml.dll"]
