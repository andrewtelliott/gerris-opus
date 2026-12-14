# G-005 BenchmarkDotNet report (raw, 2026-12-14)

```

BenchmarkDotNet v0.15.8, macOS 27.2.1 (26B131) [Darwin 27.2.0]
Apple M3 Max, 1 CPU, 14 logical and 14 physical cores
.NET SDK 10.0.405
  [Host] : .NET 10.0.16 (10.0.16, 10.0.1626.57010), Arm64 RyuJIT armv8.0-a

Toolchain=InProcessEmitToolchain  

```
| Method                                         | DocumentBytes | Mean        | Error     | StdDev    | Gen0   | Gen1   | Gen2   | Allocated |
|----------------------------------------------- |-------------- |------------:|----------:|----------:|-------:|-------:|-------:|----------:|
| **'PieceTree: insert+delete 1 char at middle'**    | **1048576**       |   **291.19 ns** |  **2.535 ns** |  **2.371 ns** | **0.2007** | **0.0072** |      **-** |    **1682 B** |
| 'AvaloniaEdit: insert+delete 1 char at middle' | 1048576       |   629.16 ns |  5.234 ns |  4.896 ns | 0.2651 | 0.0029 | 0.0010 |    2216 B |
| 'Mirror: core + TextDocument replay'           | 1048576       | 1,049.63 ns |  9.725 ns |  9.097 ns | 0.4673 | 0.1488 | 0.0019 |    3898 B |
| 'PieceTree: line start lookup'                 | 1048576       |   590.79 ns |  5.975 ns |  5.589 ns |      - |      - |      - |         - |
| 'AvaloniaEdit: GetLineByNumber'                | 1048576       |    51.35 ns |  0.544 ns |  0.509 ns |      - |      - |      - |         - |
| 'PieceTree: read 60-line viewport'             | 1048576       | 1,487.15 ns |  5.345 ns |  5.000 ns | 0.4463 |      - |      - |    3741 B |
| 'AvaloniaEdit: read 60-line viewport'          | 1048576       |   469.60 ns |  2.823 ns |  2.358 ns | 0.4468 |      - |      - |    3741 B |
| **'PieceTree: insert+delete 1 char at middle'**    | **10485760**      |   **467.40 ns** |  **1.368 ns** |  **1.280 ns** | **0.3633** | **0.0091** |      **-** |    **3042 B** |
| 'AvaloniaEdit: insert+delete 1 char at middle' | 10485760      |   801.79 ns |  3.105 ns |  2.905 ns | 0.2937 | 0.0105 | 0.0010 |    2456 B |
| 'Mirror: core + TextDocument replay'           | 10485760      | 1,488.68 ns |  7.649 ns |  7.155 ns | 0.6580 | 0.1698 | 0.0019 |    5498 B |
| 'PieceTree: line start lookup'                 | 10485760      |   687.14 ns |  4.810 ns |  4.499 ns |      - |      - |      - |         - |
| 'AvaloniaEdit: GetLineByNumber'                | 10485760      |    97.72 ns |  1.953 ns |  2.470 ns |      - |      - |      - |         - |
| 'PieceTree: read 60-line viewport'             | 10485760      | 1,693.76 ns |  9.148 ns |  7.143 ns | 0.4520 |      - |      - |    3785 B |
| 'AvaloniaEdit: read 60-line viewport'          | 10485760      |   649.83 ns | 12.768 ns | 24.293 ns | 0.4520 |      - |      - |    3785 B |
| **'PieceTree: insert+delete 1 char at middle'**    | **104857600**     |   **701.41 ns** |  **5.657 ns** |  **5.291 ns** | **0.5732** | **0.0114** |      **-** |    **4802 B** |
| 'AvaloniaEdit: insert+delete 1 char at middle' | 104857600     | 1,400.14 ns | 10.751 ns |  9.530 ns | 0.3319 | 0.0381 |      - |    2776 B |
| 'Mirror: core + TextDocument replay'           | 104857600     | 2,207.29 ns | 25.343 ns | 23.706 ns | 0.9041 | 0.0458 |      - |    7578 B |
| 'PieceTree: line start lookup'                 | 104857600     |   741.11 ns |  3.763 ns |  3.520 ns |      - |      - |      - |         - |
| 'AvaloniaEdit: GetLineByNumber'                | 104857600     |   164.13 ns |  3.114 ns |  3.198 ns |      - |      - |      - |         - |
| 'PieceTree: read 60-line viewport'             | 104857600     | 1,836.91 ns | 32.461 ns | 28.776 ns | 0.4559 |      - |      - |    3818 B |
| 'AvaloniaEdit: read 60-line viewport'          | 104857600     |   944.45 ns |  9.677 ns |  8.579 ns | 0.4559 |      - |      - |    3818 B |
