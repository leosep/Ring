# RingControl 1.0.2

A reliability release: recordings, live view, sessions and installers were hardened. No new features.

## Recording

- **Clean files.** Every MP4 starts on a keyframe (no grey or broken first seconds), and a lost packet no longer corrupts the file.
- **No gaps between segments.** The next segment starts before the previous one is closed.
- **"Continuous + events" mode now records event clips.** Before, it only recorded continuously.
- **No more self-triggering.** With "record live views" enabled in Ring, the NVR's own sessions no longer start new clips.
- **Self-healing.** A camera that stops sending video is reconnected, and failed recorders restart automatically (desktop app included).
- **Disk full.** Reported once, then retried, instead of failing on every packet.
- **Recording from a shared NVR preview** now produces a real file instead of an empty one.

## Sessions and storage

- The saved session is kept when the app starts without Internet; you can retry instead of signing in again.
- The Ring token is only ever sent to `api.ring.com`.
- The desktop app and the CLI share the session without invalidating each other.
- Settings, session and clip metadata are written atomically (safe against crashes and power loss).
- Retention never deletes a file that is being written, and clips are still found after the recordings folder is moved.

## CLI, installer and Linux

- The daemon waits for the network at boot instead of exiting; on Windows, `nvr stop` finishes recordings cleanly.
- Invalid values such as `--device abc` are now errors instead of being silently ignored.
- The installer never deletes a folder that is not RingControl's, never touches PATH if it cannot read it, and rolls back if an upgrade fails.
- Linux: the user service starts at boot, the NVR log is writable, and folders are owned by the user, not root.

## Downloads

- `RingControlSetup-1.0.2.exe` — Windows 10/11 x64 installer (self-contained).
- `RingControl-1.0.2-win-x64.zip` — portable version (no registry changes).
- `SHA256SUMS.txt` — checksums.
