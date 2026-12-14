# G-037 BenchmarkDotNet report (raw, 2026-12-14)

```

BenchmarkDotNet v0.15.8, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M3 Max, 1 CPU, 14 logical and 14 physical cores
.NET SDK 10.0.405
  [Host] : .NET 10.0.16 (10.0.16, 10.0.1626.57010), Arm64 RyuJIT armv8.0-a

Toolchain=InProcessEmitToolchain  

```
| Method                             | DocumentBytes | SliceChars | Mean          | Error       | StdDev      | Gen0    | Gen1    | Gen2    | Allocated |
|----------------------------------- |-------------- |----------- |--------------:|------------:|------------:|--------:|--------:|--------:|----------:|
| **'GetText(middle, slice)'**           | **1048576**       | **16**         |      **8.920 ns** |   **0.0884 ns** |   **0.0827 ns** |  **0.0067** |       **-** |       **-** |      **56 B** |
| 'EnumerateSegments(middle, slice)' | 1048576       | 16         |     37.019 ns |   0.3167 ns |   0.2807 ns |  0.0249 |       - |       - |     208 B |
| **'GetText(middle, slice)'**           | **1048576**       | **4096**       |    **361.869 ns** |   **6.9834 ns** |   **7.4722 ns** |  **0.9813** |       **-** |       **-** |    **8216 B** |
| 'EnumerateSegments(middle, slice)' | 1048576       | 4096       |     37.272 ns |   0.2020 ns |   0.1889 ns |  0.0249 |       - |       - |     208 B |
| **'GetText(middle, slice)'**           | **1048576**       | **262144**     | **21,825.618 ns** | **275.2798 ns** | **257.4969 ns** | **25.9705** | **25.9705** | **25.9705** |  **524397 B** |
| 'EnumerateSegments(middle, slice)' | 1048576       | 262144     |     59.758 ns |   0.4334 ns |   0.4054 ns |  0.0248 |       - |       - |     208 B |
| **'GetText(middle, slice)'**           | **104857600**     | **16**         |      **8.574 ns** |   **0.0944 ns** |   **0.0837 ns** |  **0.0067** |       **-** |       **-** |      **56 B** |
| 'EnumerateSegments(middle, slice)' | 104857600     | 16         |     90.724 ns |   1.5684 ns |   1.4671 ns |  0.0764 |  0.0001 |       - |     640 B |
| **'GetText(middle, slice)'**           | **104857600**     | **4096**       |    **358.591 ns** |   **3.2766 ns** |   **2.9046 ns** |  **0.9813** |       **-** |       **-** |    **8216 B** |
| 'EnumerateSegments(middle, slice)' | 104857600     | 4096       |     90.691 ns |   0.8383 ns |   0.7841 ns |  0.0764 |  0.0001 |       - |     640 B |
| **'GetText(middle, slice)'**           | **104857600**     | **262144**     | **14,401.198 ns** | **283.2771 ns** | **368.3403 ns** |  **2.2888** |  **2.2888** |  **2.2888** |  **524317 B** |
| 'EnumerateSegments(middle, slice)' | 104857600     | 262144     |    112.069 ns |   0.5177 ns |   0.4843 ns |  0.0764 |  0.0001 |       - |     640 B |
