# Dedicated server image for any Yeti *.Server project.
#
# Build from the repo root (the build context must contain src/ and the server project):
#   docker build -f deploy/Dockerfile -t bounce-server .
#   docker build -f deploy/Dockerfile --build-arg PROJECT=samples/Platformer.Server -t platformer-server .
# Run (the game port is UDP):
#   docker run --rm -p 7777:7777/udp bounce-server [server args...]
#
# PROJECT is the folder of the server project, relative to the repo root; its .csproj must have the folder's name.

ARG PROJECT=samples/Bounce.Server

# ---- build ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG PROJECT
WORKDIR /src

# Only what a server can depend on: build config, engine sources and samples (Dockerfile.dockerignore drops
# bin/obj). Client projects are copied but never built.
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/ src/
COPY samples/ samples/
RUN NAME="$(basename "$PROJECT")" \
 && dotnet restore "$PROJECT/$NAME.csproj" -r linux-x64

RUN NAME="$(basename "$PROJECT")" \
 && dotnet publish "$PROJECT/$NAME.csproj" -c Release -r linux-x64 --self-contained false --no-restore -o /app \
 && echo "$NAME.dll" > /app/.entrypoint

# ---- run ----
# The plain .NET runtime: no ASP.NET, no graphics libraries. Server projects must stay headless (AGENTS.md rule 1).
FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime
WORKDIR /app
COPY --from=build /app ./

# Default game port (NetServerConfig.Port). Change it here and in the port mapping if your server uses another.
EXPOSE 7777/udp

ENV DOTNET_gcServer=0 \
    DOTNET_TieredPGO=1

# Run as the image's unprivileged user.
USER $APP_UID

# HeadlessRunner shuts down cleanly on Ctrl+C (SIGINT): clients are told the server shut down.
# `docker stop` sends STOPSIGNAL, so make it SIGINT rather than SIGTERM.
STOPSIGNAL SIGINT

# exec makes dotnet PID 1 so it receives the stop signal; extra `docker run` args are passed to the server.
ENTRYPOINT ["/bin/sh", "-c", "exec dotnet \"/app/$(cat /app/.entrypoint)\" \"$@\"", "--"]
