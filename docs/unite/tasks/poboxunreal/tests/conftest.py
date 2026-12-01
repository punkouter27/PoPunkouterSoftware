"""Shared fixtures. UNITE-dependent tests carry the `unite` marker and skip when the creature contract is absent."""

import sys
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))  # the task folder: contract, env, role_obs, golden

import contract  # noqa: E402


def pytest_collection_modifyitems(config, items):
    if contract.unite_available():
        return
    skip = pytest.mark.skip(reason="PoPunkouterSoftware/docs/unite is not present in this checkout (CI)")
    for item in items:
        if "unite" in item.keywords:
            item.add_marker(skip)


@pytest.fixture(scope="session")
def iface():
    return contract.interface()


@pytest.fixture(scope="session")
def envelope():
    return contract.load_envelope()
