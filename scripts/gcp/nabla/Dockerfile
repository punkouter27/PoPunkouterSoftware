# Pre-baked Linux CUDA 12.8+ runner image for NablaMimic (∇PO) first-order RL benchmarks (Item #15).
# Built & cached in GHCR (ghcr.io/punkouter27/popunkoutersoftware-nabla-runner) via deploy.yml so
# ephemeral GCP Spot L4/A10G VMs start training immediately instead of running setup_env.sh on every boot.
#
#   docker build -f scripts/gcp/nabla/Dockerfile -t ghcr.io/punkouter27/popunkoutersoftware-nabla-runner:latest .
FROM nvidia/cuda:12.8.1-devel-ubuntu22.04

ENV DEBIAN_FRONTEND=noninteractive \
    PYTHONUTF8=1 \
    PYTHONDONTWRITEBYTECODE=1 \
    MUJOCO_GL=osmesa \
    CUDA_HOME=/usr/local/cuda

RUN apt-get update -qq \
 && apt-get install -y --no-install-recommends \
      software-properties-common build-essential cmake ninja-build git curl ca-certificates \
      libosmesa6 libgl1 libegl1 \
 && add-apt-repository -y ppa:deadsnakes/ppa \
 && apt-get update -qq \
 && apt-get install -y --no-install-recommends python3.12 python3.12-venv python3.12-dev \
 && rm -rf /var/lib/apt/lists/*

# Install uv for fast reproducible venv provisioning
RUN curl -LsSf https://astral.sh/uv/install.sh | sh
ENV PATH="/root/.local/bin:${PATH}"

WORKDIR /opt/nabla

# UNITE pinned MuJoCo + ONNX Runtime stack (from unite/python-pins.json) for immediate Sim2Sim transfer checks
RUN uv venv --python 3.12 /opt/nabla/.venv \
 && uv pip install --python /opt/nabla/.venv/bin/python \
      mujoco==4.2.0 numpy==2.5.5 onnx==1.23.2 onnxruntime==1.32.0 pyyaml==6.0.4

# Optional upstream NablaMimic source URL (passed at build time when building full GPU image)
ARG NABLA_REPO=""
ARG NABLA_REF="main"
RUN if [ -n "$NABLA_REPO" ]; then \
      git clone --depth 1 --branch "$NABLA_REF" "$NABLA_REPO" /opt/nabla/NablaMimic \
      && if [ -f /opt/nabla/NablaMimic/scripts/setup_env.sh ]; then \
           bash /opt/nabla/NablaMimic/scripts/setup_env.sh; \
         fi; \
    fi

ENV PATH="/opt/nabla/.venv/bin:${PATH}"
WORKDIR /workspace
COPY scripts/gcp/nabla/benchmark_nabla.py /opt/nabla/benchmark_nabla.py
COPY unite/tools/sim2sim_gate.py /opt/nabla/sim2sim_gate.py

CMD ["python", "/opt/nabla/benchmark_nabla.py", "--dry-run"]
