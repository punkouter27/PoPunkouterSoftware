# All training starts and ends in PoPunkouterSoftware (owner rule 2026-12-03)

- Every UNITE training run (the Unreal apps and PoRobotTrain, every creature) starts and ends in PoPunkouterSoftware. Start it from the site's
  training wizard (`/global/training`, Step 3) or from PoPunkouterSoftware's own tools, which register the run with the
  site. A run the site does not list does not count.
- The PoPunkouterSoftware site is the owner's one place to review every model and trained behaviour: training status
  (Step 4), finished behaviours and their evaluation (Step 5), export (Step 6).
- Command-line runs (`scripts/global/unite_pipeline.py`, `scripts/gcp/gcp_queue.py`) must register with the site so
  they show on Steps 4 and 5. If a run needs an option Step 3 lacks, add it to Step 3 instead of working around the
  site. No other repo trains.
