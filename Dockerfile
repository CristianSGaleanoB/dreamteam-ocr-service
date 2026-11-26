# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk@sha256:747cbade5bfd918a175ac32f8f1d931edec2c7d0d5397a3de72eaef1ac1f66d2 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY contracts/runtime/ contracts/runtime/
COPY src/OcrService.Domain/OcrService.Domain.csproj src/OcrService.Domain/
COPY src/OcrService.Application/OcrService.Application.csproj src/OcrService.Application/
COPY src/OcrService.Infrastructure/OcrService.Infrastructure.csproj src/OcrService.Infrastructure/
COPY src/OcrService.Api/OcrService.Api.csproj src/OcrService.Api/
RUN dotnet restore src/OcrService.Api/OcrService.Api.csproj -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false
COPY src/ src/
RUN dotnet publish src/OcrService.Api/OcrService.Api.csproj -c Release -o /app/publish --no-restore -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet@sha256:8af87eba5e7cdafb1514d7388be287365da97c132509e84dfe252ffd552398ca AS dotnet-runtime
FROM ghcr.io/astral-sh/uv@sha256:768543c09cfe47d3d08c3cbfffadead2029a96d19c3c05285c8b6c6f637aa3a8 AS engine
RUN sed -i 's@http://deb.debian.org/debian-security@https://snapshot.debian.org/archive/debian-security/20261104T000000Z/@; s@http://deb.debian.org/debian@https://snapshot.debian.org/archive/debian/20261104T000000Z/@' /etc/apt/sources.list.d/debian.sources \
    && apt-get -o Acquire::Check-Valid-Until=false update \
    && apt-get install --yes --no-install-recommends ghostscript=10.05.1~dfsg-1+deb13u1 libgs10=10.05.1~dfsg-1+deb13u1 libgs10-common=10.05.1~dfsg-1+deb13u1 libgs-common=10.05.1~dfsg-1+deb13u1 tesseract-ocr=5.5.0-1+b1 tesseract-ocr-eng=1:4.1.0-2 poppler-utils=25.03.0-5+deb13u4 libpoppler147=25.03.0-5+deb13u4 qpdf=12.2.0-1 libicu76 unpaper \
    && rm -rf /var/lib/apt/lists/*
COPY contracts/engine-requirements.txt /opt/engine-requirements.txt
RUN uv venv /opt/ocr --python /usr/local/bin/python3 \
    && uv pip install --python /opt/ocr/bin/python --require-hashes --only-binary=:all: --no-deps -r /opt/engine-requirements.txt \
    && echo '7d4322bd2a7749724879683fc3912cb542f19906c83bcc1a52132556427170b2  /usr/share/tesseract-ocr/5/tessdata/eng.traineddata' | sha256sum -c - \
    && test "$(/opt/ocr/bin/ocrmypdf --version)" = '17.12.1' \
    && test "$(gs --version)" = '10.05.1'
COPY --from=dotnet-runtime /usr/share/dotnet /usr/share/dotnet
ENV PATH="/opt/ocr/bin:/usr/share/dotnet:/usr/local/bin:/usr/bin:/bin" DOTNET_ROOT=/usr/share/dotnet PYTHONDONTWRITEBYTECODE=1 OMP_THREAD_LIMIT=1
WORKDIR /app
USER 1654:1654

FROM build AS migration-build
COPY tools/OcrService.Database.Migrate/ tools/OcrService.Database.Migrate/
RUN dotnet publish tools/OcrService.Database.Migrate/OcrService.Database.Migrate.csproj -c Release -o /app/migration -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false /p:UseAppHost=false

FROM dotnet-runtime AS migration

USER root

RUN apt-get update \
    && apt-get install -y --no-install-recommends libgssapi-krb5-2 \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=migration-build /app/migration .

USER 1654:1654

ENTRYPOINT ["dotnet", "OcrService.Database.Migrate.dll"]

FROM engine AS multiformat-engine
USER root
COPY contracts/multiformat-requirements.txt /opt/multiformat-requirements.txt
RUN uv pip install --python /opt/ocr/bin/python --require-hashes --only-binary=:all: --no-deps -r /opt/multiformat-requirements.txt
USER 1654:1654

FROM multiformat-engine AS multiformat
ENV ASPNETCORE_HTTP_PORTS=8080
COPY --from=build /app/publish .
COPY contracts/ contracts/
EXPOSE 8080
ENTRYPOINT ["dotnet", "OcrService.Api.dll"]

# Local deployment packaging only. Preserve the standalone multiformat and default targets.
FROM multiformat AS multiformat-local
COPY --chown=1654:1654 docker/multiformat/build_manifest.py docker/multiformat/gateway.py docker/multiformat/auxiliaries.json /app/deployment/
COPY --chown=1654:1654 docker/manifests/engine-manifest-image.compatibility-v4.json /app/deployment/engine-manifest-image.compatibility-v4.json
RUN /opt/ocr/bin/python -I -B /app/deployment/build_manifest.py

FROM scratch AS multiformat-manifests
COPY --from=multiformat-local /app/deployment/multiformat-manifest.json /multiformat-manifest.json
COPY --from=multiformat-local /app/deployment/deployment-pins.env /deployment-pins.env

FROM ghcr.io/astral-sh/uv@sha256:768543c09cfe47d3d08c3cbfffadead2029a96d19c3c05285c8b6c6f637aa3a8 AS cloud-tools
RUN sed -i 's@http://deb.debian.org/debian-security@https://snapshot.debian.org/archive/debian-security/20261104T000000Z/@; s@http://deb.debian.org/debian@https://snapshot.debian.org/archive/debian/20261104T000000Z/@' /etc/apt/sources.list.d/debian.sources \
    && apt-get -o Acquire::Check-Valid-Until=false update \
    && apt-get install --yes --no-install-recommends poppler-utils=25.03.0-5+deb13u4 libpoppler147=25.03.0-5+deb13u4 qpdf=12.2.0-1 libicu76 libgssapi-krb5-2 util-linux \
    && rm -rf /var/lib/apt/lists/*
COPY contracts/cloud-document-requirements.txt /opt/cloud-document-requirements.txt
RUN uv venv /opt/document --python /usr/local/bin/python3 \
    && uv pip install --python /opt/document/bin/python --require-hashes --only-binary=:all: --no-deps -r /opt/cloud-document-requirements.txt \
    && uv pip check --python /opt/document/bin/python \
    && ! command -v tesseract && ! command -v ocrmypdf
COPY --from=dotnet-runtime /usr/share/dotnet /usr/share/dotnet
ENV PATH="/opt/document/bin:/usr/share/dotnet:/usr/local/bin:/usr/bin:/bin" DOTNET_ROOT=/usr/share/dotnet PYTHONDONTWRITEBYTECODE=1
RUN apt-get -o Acquire::Check-Valid-Until=false update \
    && apt-get install --yes --no-install-recommends openjdk-21-jre-headless \
    && rm -rf /var/lib/apt/lists/*
ADD --checksum=sha256:04415ef3f149526a3048b9889723e81320ddf013bd891bcc7f0f297f3eadcc23 https://software.verapdf.org/releases/1.30/verapdf-greenfield-1.30.4-installer.zip /tmp/verapdf-installer.zip
COPY docker/azure/verapdf-install.xml /tmp/verapdf-install.xml
RUN /opt/document/bin/python -I -B -c "import zipfile; zipfile.ZipFile('/tmp/verapdf-installer.zip').extractall('/tmp/verapdf-installer')" \
    && java -jar /tmp/verapdf-installer/verapdf-greenfield-1.30.4/verapdf-izpack-installer-1.30.4.jar /tmp/verapdf-install.xml \
    && /opt/verapdf/verapdf --version \
    && rm -rf /tmp/verapdf-installer /tmp/verapdf-installer.zip /tmp/verapdf-install.xml
COPY --chmod=755 docker/azure/verify-pdfa.sh /usr/local/bin/ocr-verapdf

FROM cloud-tools AS cloud
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 Ocr__Provider=local Ocr__CloudEnabled=false
COPY --from=build /app/publish .
COPY contracts/ contracts/
COPY --chown=1654:1654 docker/multiformat/gateway.py /app/deployment/gateway.py
USER 1654:1654
EXPOSE 8080
HEALTHCHECK --interval=10s --timeout=9s CMD ["dotnet", "OcrService.Api.dll", "--probe-liveness"]
ENTRYPOINT ["dotnet", "OcrService.Api.dll"]

FROM engine AS final
ENV ASPNETCORE_HTTP_PORTS=8080
COPY --from=build /app/publish .
COPY contracts/ contracts/
EXPOSE 8080
ENTRYPOINT ["dotnet", "OcrService.Api.dll"]
