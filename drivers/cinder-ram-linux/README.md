# cinder-ram-linux: RAM acquisition on Linux

The plan is to use [LiME](https://github.com/504ensicsLabs/LiME), the usual kernel module for
this, instead of writing one. It writes a format that Volatility 3 reads.

## Status

**A plan. There is no code yet.** Cinder does not look for LiME and does not load it. Build and
run LiME yourself and open the dump in the Memory tool.

Planned:

1. Detect the running kernel (`uname -r`).
2. Look for a `lime-<kernel>.ko` built for it next to the program.
3. If it is there, load it with an output path and wait for it to finish.
4. If not, say how to build LiME for this kernel.

## TODO

- [ ] CI step to pre-build LiME for popular kernels (Ubuntu LTS, Debian stable, Arch -lts)
- [ ] Add Cinder-side entropy/length sanity checks on the captured `.lime` before signalling success
- [ ] Document the `/proc/kcore` fallback for kernels that block kernel modules
