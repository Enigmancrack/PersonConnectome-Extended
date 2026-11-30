#!/usr/bin/env python3
"""Visualize the PersonConnectome brain map.

Prerequisite: run the runtime test suite once (it dumps the soma map to
<tempdir>/opencode/brainmap.csv) or set BRAINMAP_CSV to a dump produced by the
BundledPayloadIdentity test. Then run this script to regenerate the PNGs.

Output:
  brainmap_full.png      - whole brain, colored by neuron family
  brainmap_human.png     - appended human circuits only
  brainmap_density.png   - soma x-position density
"""
import csv, os, tempfile
import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt
import numpy as np

csv_path = os.environ.get("BRAINMAP_CSV", os.path.join(tempfile.gettempdir(), "opencode", "brainmap.csv"))
out_dir = os.environ.get("OUT_DIR", os.path.dirname(os.path.abspath(__file__)) + "/../artifacts/viz")
os.makedirs(out_dir, exist_ok=True)

pts = []
with open(csv_path) as f:
    for row in csv.DictReader(f):
        pts.append((int(row["neuronId"]), float(row["x"]), float(row["z"]), row["className"]))
xs = np.array([p[1] for p in pts]); zs = np.array([p[2] for p in pts])
cls = [p[3] for p in pts]

def family(c):
    if c.startswith("human_"): return "human"
    if c.startswith("cb_"): return "central brain"
    if c.startswith("ol_"): return "optic lobe"
    if c.startswith("vnc_"): return "VNC"
    if c.startswith("visual_"): return "visual"
    if c in ("ascending_neuron","descending_neuron","efferent_ascending","efferent_descending"): return "projection"
    if c == "unannotated": return "unannotated"
    return "other"

fam_color = {"human":"#e74c3c","central brain":"#3498db","optic lobe":"#9b59b6",
    "VNC":"#2ecc71","visual":"#f39c12","projection":"#1abc9c",
    "unannotated":"#95a5a6","other":"#7f8c8d"}
fams = np.array([family(c) for c in cls])

fig, ax = plt.subplots(figsize=(12, 10), dpi=150)
for fam in ["optic lobe","VNC","visual","central brain","projection","unannotated","other","human"]:
    m = fams == fam
    if not m.any(): continue
    ax.scatter(xs[m], zs[m], s=0.3, c=fam_color[fam], label=fam, alpha=0.5, linewidths=0)
ax.set_aspect("equal"); ax.set_title("PersonConnectome brain map - %d somata" % len(pts))
ax.set_xlabel("x"); ax.set_ylabel("z")
ax.legend(markerscale=8, loc="lower right", fontsize=9)
fig.tight_layout(); fig.savefig(os.path.join(out_dir, "brainmap_full.png")); plt.close(fig)

hm = np.array([c.startswith("human_") for c in cls])
fig2, ax2 = plt.subplots(figsize=(10, 8), dpi=150)
for i, c in enumerate(sorted(set(c for c in cls if c.startswith("human_")))):
    m = np.array([cls[j] == c for j in range(len(cls))])
    ax2.scatter(xs[m], zs[m], s=2.0, c=[plt.get_cmap("tab10")(i % 10)], label=c, alpha=0.7, linewidths=0)
ax2.set_aspect("equal"); ax2.set_title("Appended human circuits - %d somata" % int(hm.sum()))
ax2.set_xlabel("x"); ax2.set_ylabel("z")
ax2.legend(markerscale=4, loc="best", fontsize=8)
fig2.tight_layout(); fig2.savefig(os.path.join(out_dir, "brainmap_human.png")); plt.close(fig2)

fig3, ax3 = plt.subplots(figsize=(12, 4), dpi=150)
ax3.hist(xs, bins=200, color="#3498db", alpha=0.7)
ax3.set_title("Soma x-position density"); ax3.set_xlabel("x"); ax3.set_ylabel("count")
fig3.tight_layout(); fig3.savefig(os.path.join(out_dir, "brainmap_density.png")); plt.close(fig3)
print("wrote PNGs to", out_dir)
