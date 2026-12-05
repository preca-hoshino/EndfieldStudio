# Performance & Optimizations

Measured on Ryzen 16-core, 64GB RAM, NVMe + tmpfs (`/dev/shm`) scratch.

## Benchmarks

| Scenario                                       | Count        | Time    | Output Size | Notes                                       |
| ---------------------------------------------- | ------------ | ------- | ----------- | ------------------------------------------- |
| Stage 1 full dump (Bundle)                     | 257,434      | 30.4 s  | —           | RSS 268 MB, byte-identical to fluffy-dumper |
| Image extract full pipeline (no filter)        | 257k bundles | \~9 min | \~58 GB     | 16 threads, \~25k PNGs                      |
| Image extract with classify + exclude-material | 257k bundles | \~9 min | \~50 GB     | 51 category dirs                            |
| Table → JSON                                   | 629          | <1 s    | —           | byte-identical to fluffy-dumper             |
| Lua decrypt                                    | 1,174        | <1 s    | —           | —                                           |
| Audio WEM (Chinese voice)                      | 26,583       | 5.8 s   | 1.2 GB      | 16 threads                                  |
| Audio WAV (Chinese voice)                      | 26,583       | 22.7 s  | 12 GB       | PCM 16-bit 48kHz                            |
| Audio MP3 CBR 128 (Chinese voice)              | 26,583       | 2m 44s  | 1.8 GB      | 85% size reduction vs WAV                   |
| Video USM → MP4 (all)                          | 464          | 22.7 s  | 4.9 GB      | ffmpeg stream copy                          |

## Optimizations over upstream AnimeStudio.CLI

| Aspect             | AnimeStudio.CLI (upstream)    | EndfieldStudio                                      | Speedup                   |
| ------------------ | ----------------------------- | --------------------------------------------------- | ------------------------- |
| Pipeline           | Serial `foreach` over bundles | Channel-based producer/consumer, N-thread Stage 2+3 | \~16× (CPU bound)         |
| PNG compression    | Always Level6 (slow)          | `--png-compression none/fast/default`, default fast | \~10× PNG write           |
| Memory             | LOH never compacted           | Per-200-bundle LOH GC + memory budget cap           | OOM-safe at 250k+         |
| Decryption scratch | Disk temp files               | /dev/shm tmpfs                                      | Zero disk IO mid-pipeline |
| Audio backend      | None                          | vgmstream-cli + ffmpeg pipe                         | New capability            |
| Video backend      | None                          | Native C# USM demuxer + ffmpeg copy                 | New capability            |

End-to-end image extract: \~70× faster than upstream (524s vs \~10 hours estimated).
