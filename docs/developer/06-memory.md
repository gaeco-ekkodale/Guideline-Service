# Memory

Memory, not throughput, limits this service.

- **Streamed reading.** `GuidelineFileReader` copies the file to a temporary file and
  `StreamedGuideline` indexes it in one pass (`Utf8JsonReader`), then builds the events one
  classification at a time, reading values again from the file. For IFC 4.3 that is an index of
  about 20 MB instead of an object graph of about 520 MB. A file it does not read exactly as
  Guideline.Model would is read with Guideline.Model instead (logged as a warning); the tests compare
  both readers byte for byte.
- **One guideline at a time** per process (`GuidelineParseGate`); a hand-over to the publication is
  dropped after 60 s and the file read again.
- **Events** are hashed without buffering; only sent events get a byte array. The producer queues
  at most 32 MB or 1,000 messages; at most 16 messages or 8 MB are in flight.
- After a cycle that read a guideline or the topic, the heap is compacted and returned.

## Runtime settings

Runtime settings are `ENV` lines in `Server/Api/Dockerfile` (the CI image sets the same); a deployment can
override each:

| Setting | Value | Why |
|---|---|---|
| `DOTNET_gcServer` | `0` | Workstation GC: one heap instead of one per core |
| `DOTNET_gcConcurrent` | `0` | No background GC thread |
| `DOTNET_GCConserveMemory` | `5` | Compacts sooner instead of growing the heap |
| `DOTNET_GCLOHThreshold` | `0x120000` | Event bodies (up to 1 MB) stay out of the large object heap |
| `DOTNET_GCHeapHardLimit` | `0x40000000` | 1 GiB safety net; a guideline only Guideline.Model reads still fits |
| `DOTNET_TieredPGO` | `0` | No profile instrumentation |
| `MALLOC_ARENA_MAX` | `2` | No malloc arena per native thread |
