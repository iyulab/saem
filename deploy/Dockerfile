# syntax=docker/dockerfile:1
#
# saem's hosts, built from this source tree — nothing needs to be installed on the machine but Docker.
# Build from the repository root:   docker build -f deploy/Dockerfile --target <mcp|admin|executor|author> .
# An image that is given to others says which commit it is: --build-arg REVISION=$(git rev-parse HEAD) --build-arg VERSION=<version> --build-arg CREATED=$(date -u +%FT%TZ)
# The reference compose file (deploy/compose.yaml) builds the targets it needs.

ARG DOTNET_SDK=mcr.microsoft.com/dotnet/sdk:11.0.101
ARG DOTNET_RUNTIME=mcr.microsoft.com/dotnet/aspnet:11.0

FROM ${DOTNET_SDK} AS build
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/ src/
RUN dotnet publish src/Saem.Mcp -c Release -o /out/mcp \
 && dotnet publish src/Saem.Admin -c Release -o /out/admin \
 && dotnet publish src/Saem.Materialization.Cli -c Release -o /out/executor \
 && dotnet publish src/Saem.Authoring.Cli -c Release -o /out/author

FROM ${DOTNET_RUNTIME} AS base

# What each image has to say about the parts it is made of, read from those parts (/licenses in the image).
FROM build AS notices
ARG DOTNET_RUNTIME
ADD https://github.com/iyulab/dotnet-ci-actions.git#e776816570f8a0ced0e0be00b73e1cab23c223e3:image-notices /notices
COPY LICENSE ./
COPY --from=base /var/lib/dpkg/status /base/status
COPY --from=base /usr/share/doc /base/doc
RUN for host in mcp:Saem.Mcp admin:Saem.Admin executor:saem-materialize author:saem-author; do \
      name=${host%%:*} \
      && dotnet run --file /notices/notices.cs saem "/out/$name/${host#*:}.deps.json" "/out/licenses/$name" "$DOTNET_RUNTIME" /base \
      && cp LICENSE "/out/licenses/$name/" || exit 1; \
    done

# Each host runs as the image's unprivileged user and listens where ASPNETCORE_URLS says (the compose file sets it).
FROM base AS runtime-base
ARG REVISION=unknown
# Left empty, it says nothing; left out, the image would carry the date of the base image.
ARG CREATED=
ARG VERSION=unknown
ARG DOTNET_RUNTIME
LABEL org.opencontainers.image.source="https://github.com/iyulab/saem" \
      org.opencontainers.image.revision="${REVISION}" \
      org.opencontainers.image.created="${CREATED}" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.base.name="${DOTNET_RUNTIME}" \
      org.opencontainers.image.licenses="AGPL-3.0-only"
WORKDIR /app
# /data holds what a host keeps between runs (the catalog, the draft, the records); a named volume mounted there
# starts with this owner.
RUN mkdir /data && chown app:app /data
USER app

FROM runtime-base AS mcp
LABEL org.opencontainers.image.title="saem mcp" \
      org.opencontainers.image.description="Answers lookups over an ontology, as the person asking"
COPY --from=notices /out/licenses/mcp /licenses
COPY --from=build /out/mcp ./
ENTRYPOINT ["dotnet", "Saem.Mcp.dll"]

FROM runtime-base AS admin
LABEL org.opencontainers.image.title="saem admin" \
      org.opencontainers.image.description="The admin API: drafts, confirmations and the questions put to a person"
COPY --from=notices /out/licenses/admin /licenses
COPY --from=build /out/admin ./
ENTRYPOINT ["dotnet", "Saem.Admin.dll"]

FROM runtime-base AS executor
LABEL org.opencontainers.image.title="saem executor" \
      org.opencontainers.image.description="Runs the materialization passes of one group"
COPY --from=notices /out/licenses/executor /licenses
COPY --from=build /out/executor ./
ENTRYPOINT ["dotnet", "saem-materialize.dll"]

FROM runtime-base AS author
LABEL org.opencontainers.image.title="saem author" \
      org.opencontainers.image.description="Drafts an ontology from what the sources hold"
COPY --from=notices /out/licenses/author /licenses
COPY --from=build /out/author ./
ENTRYPOINT ["dotnet", "saem-author.dll"]

# The two images below are helpers of the install and are built where they are used. They are not published: they carry no list of
# what Alpine and Python bring.

# The install step's one-shot jobs: they talk to the services over HTTP with curl and jq, and nothing else.
FROM alpine:3.22 AS provision
RUN apk add --no-cache curl jq
COPY deploy/provision /provision
# The data and secrets directories belong to the unprivileged user the other images run as (uid 1654), so a named volume
# mounted on them starts with that owner.
RUN mkdir /data /secrets && chown 1654:1654 /data /secrets
USER 1654
ENTRYPOINT ["/bin/sh"]

# The check against the sample (deploy/check/check.py): Python's standard library, and psql to look for an erased value in the database.
FROM python:3.13-alpine AS check
RUN apk add --no-cache postgresql-client
COPY deploy/check /check
USER 1654
ENTRYPOINT ["python", "/check/check.py"]
