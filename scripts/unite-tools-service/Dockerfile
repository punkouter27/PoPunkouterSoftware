# UNITE tools service (owner, 2026-12-09): Python + MuJoCo + Blender + the repo's UNITE tools, run by an Azure Container App
# that scales to zero. Built from the repo root by deploy.yml:
#   docker build -f scripts/unite-tools-service/Dockerfile .
# The allow-list of what goes in is Dockerfile.dockerignore next to this file.
FROM python:3.12-slim-bookworm

# libosmesa6: MuJoCo's software renderer for the turntable GIF (MUJOCO_GL=osmesa, as in CI).
# The X/GL libraries are what headless Blender links against even with -b.
RUN apt-get update -qq \
 && apt-get install -y --no-install-recommends libosmesa6 libgl1 libegl1 libx11-6 libxi6 libxxf86vm1 libxfixes3 \
      libxrender1 libxkbcommon0 libsm6 libice6 xz-utils ca-certificates curl gnupg git git-lfs openssh-client rsync \
 && curl -fsSL https://packages.cloud.google.com/apt/doc/apt-key.gpg | gpg --dearmor -o /usr/share/keyrings/cloud.google.gpg \
 && echo "deb [signed-by=/usr/share/keyrings/cloud.google.gpg] https://packages.cloud.google.com/apt cloud-sdk main" > /etc/apt/sources.list.d/google-cloud-sdk.list \
 && apt-get update -qq \
 && apt-get install -y --no-install-recommends google-cloud-cli \
 && git lfs install --system \
 && rm -rf /var/lib/apt/lists/*

# Blender (phase 5, owner 2026-12-09): an uploaded .fbx is converted to .glb with headless Blender, as on the PC
# (Blender 5.3). The official Linux build, checked against the release's published sha256, then started once so a
# missing library fails the image build, not the first upload.
ARG BLENDER_VERSION=5.3.0
ARG BLENDER_SHA256=dacb8264197a3f7fda6001285a5a506fc97ee943881261c2c3bd63c882f22e05
# download.blender.org refuses GitHub's runners (403, 2026-12-10), so the official mirrors are tried in turn; the
# sha256 decides, whichever answers.
RUN file="Blender${BLENDER_VERSION%.*}/blender-${BLENDER_VERSION}-linux-x64.tar.xz" \
 && for base in https://download.blender.org/release https://mirrors.ocf.berkeley.edu/blender/release \
      https://ftp.nluug.nl/pub/graphics/blender/release https://mirror.clarkson.edu/blender/release \
      https://ftp.halifax.rwth-aachen.de/blender/release; do \
      curl -fsSL --retry 2 -o /tmp/blender.tar.xz "$base/$file" \
        && echo "${BLENDER_SHA256}  /tmp/blender.tar.xz" | sha256sum -c - && break; \
      echo "no good copy from $base"; rm -f /tmp/blender.tar.xz; \
    done \
 && test -f /tmp/blender.tar.xz \
 && mkdir -p /opt/blender \
 && tar -xJf /tmp/blender.tar.xz -C /opt/blender --strip-components=1 \
 && rm /tmp/blender.tar.xz \
 && ln -s /opt/blender/blender /usr/local/bin/blender \
 && blender -b --factory-startup --python-expr "import bpy; print('blender ok', bpy.app.version_string)" | grep "blender ok"

# CPU torch only (render_brain.py imports unite_train); the rest pinned as in unite/tools/pyproject.toml.
RUN pip install --no-cache-dir --index-url https://download.pytorch.org/whl/cpu torch==2.14.1 \
 && pip install --no-cache-dir mujoco==4.2.0 numpy==2.5.5 onnx==1.23.2 onnxruntime==1.32.0 \
      pillow==13.0.0 pyyaml==6.0.4 azure-identity==1.27.1 azure-storage-blob==12.31.1 google-colab-cli==0.8.1

ENV PYTHONUTF8=1 PYTHONDONTWRITEBYTECODE=1 MUJOCO_GL=osmesa PORT=8080 UNITE_REPO=/app BLENDER=/opt/blender/blender
WORKDIR /app
COPY unite unite
COPY scripts/global scripts/global
COPY scripts/gcp scripts/gcp
COPY src/PoPunkouterSoftware.Api/App_Data/global/unite_gallery src/PoPunkouterSoftware.Api/App_Data/global/unite_gallery
COPY scripts/unite-tools-service/server.py scripts/unite-tools-service/server.py
COPY scripts/unite-tools-service/run_factory_job.py scripts/unite-tools-service/run_factory_job.py
# brains.py publishes with `az storage blob`: a small stand-in on the app's managed identity, not the whole CLI.
COPY scripts/unite-tools-service/az_shim.py /usr/local/bin/az
RUN chmod 755 /usr/local/bin/az

RUN useradd --create-home --uid 10001 unite && chown -R unite /app
USER unite
EXPOSE 8080
CMD ["python", "scripts/unite-tools-service/server.py"]
