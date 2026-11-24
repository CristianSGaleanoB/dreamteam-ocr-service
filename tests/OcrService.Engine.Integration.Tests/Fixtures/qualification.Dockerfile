FROM build AS qualification-test-build
COPY contracts/ contracts/
COPY tests/Directory.Build.props tests/Directory.Build.props
COPY tests/OcrService.Engine.Integration.Tests/ tests/OcrService.Engine.Integration.Tests/
RUN dotnet build tests/OcrService.Engine.Integration.Tests/OcrService.Engine.Integration.Tests.csproj -c Release -o /qualification -p:EnableSourceControlManagerQueries=false -p:EnableSourceLink=false -p:UseSharedCompilation=false

FROM multiformat AS qualification
USER root
COPY --from=build /usr/share/dotnet/sdk/ /usr/share/dotnet/sdk/
COPY --from=qualification-test-build /qualification/ /app/qualification/
COPY qualification/ /qualification/
RUN chmod -R a+rX /qualification
USER 1654:1654
RUN cd /app/qualification/contracts \
    && sha256sum --check manifest.sha256 \
    && for resource in \
        engine-requirements.txt multiformat-requirements.txt \
        /app/qualification/OcrService.Infrastructure.dll \
        /app/qualification/OcrService.Application.dll \
        /app/qualification/PaperlessAcl.Contracts.dll \
        /app/qualification/OcrService.Engine.Integration.Tests.dll \
        /app/qualification/OcrService.Engine.Integration.Tests.deps.json \
        /app/qualification/OcrService.Engine.Integration.Tests.runtimeconfig.json \
        /app/qualification/Engines/prepare_image.py \
        /app/qualification/Engines/prepare_multiformat.py \
        /app/qualification/Engines/process_multiformat.py \
        /qualification/engine-baseline.json \
        /qualification/qualification_inside.py \
        /qualification/qualification_relay.py \
        /qualification/generate_multiformat.py \
        /opt/ocr/bin/python /opt/ocr/bin/ocrmypdf \
        /usr/bin/tesseract /usr/bin/gs /usr/bin/pdftotext /usr/bin/qpdf /usr/bin/setsid \
        /usr/share/tesseract-ocr/5/tessdata/eng.traineddata; \
       do test -r "$resource" && test -s "$resource" \
           || { printf 'Missing or unreadable qualification resource: %s\n' "$resource"; exit 1; }; \
       done
ENTRYPOINT ["/opt/ocr/bin/python", "-I", "-B", "/qualification/qualification_inside.py"]
