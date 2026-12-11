# UNITE tools service (owner, 2026-12-09): Python + MuJoCo + the repo's UNITE tools, run by an Azure Container App
# that scales to zero. Built from the repo root by deploy.yml:
#   docker build -f scripts/unite-tools-service/Dockerfile .
# The allow-list of what goes in is Dockerfile.dockerignore next to this file.
FROM python:3.12-slim-bookworm

# libosmesa6: MuJoCo's software renderer for the run report and the smoke check (MUJOCO_GL=osmesa, as in CI).
# libgl1 and libegl1 are what it loads; ca-certificates is for the HTTPS calls to the bucket and the blob store.
RUN apt-get update -qq \
 && apt-get install -y --no-install-recommends libosmesa6 libgl1 libegl1 ca-certificates \
 && rm -rf /var/lib/apt/lists/*

# CPU torch only (render_brain.py imports unite_train); the rest pinned as in docs/unite/tools/pyproject.toml.
RUN pip install --no-cache-dir --index-url https://download.pytorch.org/whl/cpu torch==2.14.1 \
 && pip install --no-cache-dir jsonschema==4.26.0 mujoco==4.1.0 numpy==2.5.5 onnx==1.23.2 onnxruntime==1.32.0 \
      pillow==13.0.0 pyyaml==6.0.4 azure-identity==1.27.1 azure-storage-blob==12.31.1

ENV PYTHONUTF8=1 PYTHONDONTWRITEBYTECODE=1 MUJOCO_GL=osmesa PORT=8080 UNITE_REPO=/app
WORKDIR /app
COPY docs/unite docs/unite
COPY scripts/global scripts/global
COPY src/PoPunkouterSoftware.Api/App_Data/global/unite_gallery src/PoPunkouterSoftware.Api/App_Data/global/unite_gallery
COPY scripts/unite-tools-service/server.py scripts/unite-tools-service/server.py
# brains.py publishes with `az storage blob`: a small stand-in on the app's managed identity, not the whole CLI.
COPY scripts/unite-tools-service/az_shim.py /usr/local/bin/az
RUN chmod 755 /usr/local/bin/az

RUN useradd --create-home --uid 10001 unite && chown -R unite /app
USER unite
EXPOSE 8080
CMD ["python", "scripts/unite-tools-service/server.py"]
