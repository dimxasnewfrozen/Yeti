# Dedicated server image for any Yeti *.Server project, built from source.
#
# Build from the repo root (the build context must contain src/ and the server project):
#   docker build -f deploy/Dockerfile -t bounce-server .
#   docker build -f deploy/Dockerfile --build-arg PROJECT=samples/Platformer.Server -t platformer-server .
# Run (the game port is UDP):
#   docker run --rm -p 7777:7777/udp bounce-server [server args...]
#
# PROJECT is the folder of the server project, relative to the repo root; its .csproj must have the folder's name.
#
# The server is published exactly like `bash samples/publish.sh <Sample> --no-client --rid linux-x64` (Yeti.Build, M13):
# self-contained and ReadyToRun, with the headless check. That command also writes a Dockerfile next to its dist/
# output, which builds the same image from an already published folder without the SDK image (see deploy/README.md).

ARG PROJECT=samples/Bounce.Server

# ---- build ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT
WORKDIR /src

# Only what a server can depend on: build config, engine sources (with src/Yeti.Build) and samples
# (Dockerfile.dockerignore drops bin/obj). Client projects are copied but never built.
COPY global.json Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/ src/
COPY samples/ samples/
RUN NAME="$(basename "$PROJECT")" \
 && dotnet restore "$PROJECT/$NAME.csproj" -r linux-x64 -p:SelfContained=true -p:PublishReadyToRun=true

# Yeti.Build's publish defaults: self-contained, ReadyToRun; fails if graphics libraries reach the output.
RUN NAME="$(basename "$PROJECT")" \
 && dotnet publish "$PROJECT/$NAME.csproj" -c Release -r linux-x64 --no-restore -o /app -p:YetiDockerfile=false \
 && echo "$NAME" > /app/.entrypoint

# ---- run ----
# Only the native libraries .NET needs: the server carries its own runtime. No graphics libraries (AGENTS.md rule 1).
FROM mcr.microsoft.com/dotnet/runtime-deps:10.0 AS runtime
WORKDIR /app
COPY --from=build /app ./

# Default game port (NetServerConfig.Port). Change it here and in the port mapping if your server uses another.
EXPOSE 7777/udp

ENV DOTNET_gcServer=0 \
    DOTNET_TieredPGO=1

# Crash reports (D-075): Yeti's report folders and the runtime's native-crash dumps go to /data/crashes. Keep them with
# a volume (-v /srv/crashes:/data/crashes). The same lines as Yeti.Build's generated Dockerfile (YetiServerCrashDumps).
RUN mkdir -p /data/crashes && chown $APP_UID /data/crashes
ENV YETI_CRASH_DIR=/data/crashes \
    DOTNET_DbgEnableMiniDump=1 \
    DOTNET_DbgMiniDumpType=1 \
    DOTNET_DbgMiniDumpName=/data/crashes/core.%e.%p.%t \
    DOTNET_EnableCrashReport=1

# Run as the image's unprivileged user.
USER $APP_UID

# HeadlessRunner shuts down cleanly on SIGINT and SIGTERM: clients are told the server shut down.
# SIGINT kept explicitly; either works.
STOPSIGNAL SIGINT

# exec makes the server PID 1 so it receives the stop signal; extra `docker run` args are passed to the server.
ENTRYPOINT ["/bin/sh", "-c", "exec \"/app/$(cat /app/.entrypoint)\" \"$@\"", "--"]
