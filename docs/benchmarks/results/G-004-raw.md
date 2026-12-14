# G-004 raw results (2026-12-14 14:11 EST, commit 8ac80c2)

- `prototypes/Gerris.Proto.Desktop/bin/Release/net10.0/Gerris.Proto.Desktop`: Mach-O 64-bit executable arm64
- `artifacts/proto/r2r/Gerris.Proto.Desktop`: Mach-O 64-bit executable arm64
- `artifacts/proto/aot/Gerris.Proto.Desktop`: Mach-O 64-bit executable arm64

## jit-fluent

```text
run  1: start   503.4 ms (in-process   490.7 ms)  footprint  121.8 MiB  rss  161.4 MiB  tree  121.8 MiB / 1 proc
run  2: start   444.8 ms (in-process   436.2 ms)  footprint  121.7 MiB  rss  161.3 MiB  tree  121.7 MiB / 1 proc
run  3: start   464.9 ms (in-process   456.3 ms)  footprint  121.5 MiB  rss  161.1 MiB  tree  121.5 MiB / 1 proc
run  4: start   438.9 ms (in-process   430.6 ms)  footprint  121.6 MiB  rss  161.2 MiB  tree  121.6 MiB / 1 proc
run  5: start   475.4 ms (in-process   466.4 ms)  footprint  121.9 MiB  rss  161.5 MiB  tree  121.9 MiB / 1 proc
run  6: start   442.2 ms (in-process   433.6 ms)  footprint  121.5 MiB  rss  161.2 MiB  tree  121.5 MiB / 1 proc
run  7: start   441.8 ms (in-process   433.4 ms)  footprint  121.5 MiB  rss  161.1 MiB  tree  121.5 MiB / 1 proc
run  8: start   464.8 ms (in-process   456.1 ms)  footprint  121.9 MiB  rss  161.6 MiB  tree  121.9 MiB / 1 proc
run  9: start   445.7 ms (in-process   436.7 ms)  footprint  121.7 MiB  rss  161.3 MiB  tree  121.7 MiB / 1 proc
run 10: start   477.4 ms (in-process   468.6 ms)  footprint  121.7 MiB  rss  161.3 MiB  tree  121.7 MiB / 1 proc
run 11: start   451.8 ms (in-process   443.4 ms)  footprint  122.0 MiB  rss  161.6 MiB  tree  122.0 MiB / 1 proc
run 12: start   480.2 ms (in-process   470.2 ms)  footprint  121.7 MiB  rss  161.3 MiB  tree  121.7 MiB / 1 proc
run 13: start   458.9 ms (in-process   450.4 ms)  footprint  121.8 MiB  rss  161.4 MiB  tree  121.8 MiB / 1 proc
run 14: start   480.9 ms (in-process   472.1 ms)  footprint  121.8 MiB  rss  161.5 MiB  tree  121.8 MiB / 1 proc
run 15: start   441.8 ms (in-process   433.5 ms)  footprint  121.4 MiB  rss  161.0 MiB  tree  121.4 MiB / 1 proc
run 16: start   456.7 ms (in-process   448.1 ms)  footprint  121.6 MiB  rss  161.2 MiB  tree  121.6 MiB / 1 proc
run 17: start   466.4 ms (in-process   457.3 ms)  footprint  121.9 MiB  rss  161.6 MiB  tree  121.9 MiB / 1 proc
run 18: start   447.5 ms (in-process   439.3 ms)  footprint  121.4 MiB  rss  161.0 MiB  tree  121.4 MiB / 1 proc
run 19: start   464.1 ms (in-process   455.5 ms)  footprint  121.3 MiB  rss  160.9 MiB  tree  121.3 MiB / 1 proc
run 20: start   444.3 ms (in-process   435.9 ms)  footprint  122.3 MiB  rss  161.9 MiB  tree  122.3 MiB / 1 proc

| label | runs | start median ms | start p95 ms | first-run ms | in-process median ms | footprint median MiB | footprint max MiB | RSS median MiB | tree footprint median MiB |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| jit-fluent | 20 | 456.7 | 480.9 | 503.4 | 448.1 | 121.7 | 122.3 | 161.3 | 121.7 |
```

## jit-simple

```text
run  1: start   457.8 ms (in-process   445.0 ms)  footprint  110.5 MiB  rss  150.0 MiB  tree  110.5 MiB / 1 proc
run  2: start   449.6 ms (in-process   441.1 ms)  footprint  110.1 MiB  rss  149.6 MiB  tree  110.1 MiB / 1 proc
run  3: start   461.3 ms (in-process   452.6 ms)  footprint  110.3 MiB  rss  149.8 MiB  tree  110.3 MiB / 1 proc
run  4: start   457.6 ms (in-process   448.8 ms)  footprint  110.4 MiB  rss  149.9 MiB  tree  110.4 MiB / 1 proc
run  5: start   499.2 ms (in-process   490.5 ms)  footprint  110.5 MiB  rss  150.0 MiB  tree  110.5 MiB / 1 proc
run  6: start   456.9 ms (in-process   448.2 ms)  footprint  110.1 MiB  rss  149.6 MiB  tree  110.1 MiB / 1 proc
run  7: start   484.2 ms (in-process   475.4 ms)  footprint  110.5 MiB  rss  150.1 MiB  tree  110.5 MiB / 1 proc
run  8: start   467.7 ms (in-process   459.0 ms)  footprint  110.3 MiB  rss  149.9 MiB  tree  110.3 MiB / 1 proc
run  9: start   475.6 ms (in-process   466.7 ms)  footprint  110.4 MiB  rss  150.0 MiB  tree  110.4 MiB / 1 proc
run 10: start   474.8 ms (in-process   466.2 ms)  footprint  110.2 MiB  rss  149.7 MiB  tree  110.2 MiB / 1 proc
run 11: start   453.1 ms (in-process   445.0 ms)  footprint  110.3 MiB  rss  149.9 MiB  tree  110.3 MiB / 1 proc
run 12: start   496.4 ms (in-process   487.0 ms)  footprint  110.4 MiB  rss  149.9 MiB  tree  110.4 MiB / 1 proc
run 13: start   496.5 ms (in-process   487.8 ms)  footprint  110.8 MiB  rss  150.4 MiB  tree  110.8 MiB / 1 proc
run 14: start   494.2 ms (in-process   484.8 ms)  footprint  110.5 MiB  rss  150.0 MiB  tree  110.5 MiB / 1 proc
run 15: start   489.2 ms (in-process   479.9 ms)  footprint  110.5 MiB  rss  150.0 MiB  tree  110.5 MiB / 1 proc
run 16: start   454.1 ms (in-process   445.3 ms)  footprint  110.5 MiB  rss  150.0 MiB  tree  110.5 MiB / 1 proc
run 17: start   499.1 ms (in-process   488.8 ms)  footprint  110.8 MiB  rss  150.4 MiB  tree  110.8 MiB / 1 proc
run 18: start   452.9 ms (in-process   444.5 ms)  footprint  110.4 MiB  rss  149.9 MiB  tree  110.4 MiB / 1 proc
run 19: start   465.7 ms (in-process   457.1 ms)  footprint  110.0 MiB  rss  149.6 MiB  tree  110.0 MiB / 1 proc
run 20: start   462.1 ms (in-process   453.6 ms)  footprint  110.3 MiB  rss  149.8 MiB  tree  110.3 MiB / 1 proc

| label | runs | start median ms | start p95 ms | first-run ms | in-process median ms | footprint median MiB | footprint max MiB | RSS median MiB | tree footprint median MiB |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| jit-simple | 20 | 465.7 | 499.1 | 457.8 | 457.1 | 110.4 | 110.8 | 149.9 | 110.4 |
```

## r2r-fluent

```text
run  1: start  1099.9 ms (in-process  1087.4 ms)  footprint  120.0 MiB  rss  159.8 MiB  tree  120.0 MiB / 1 proc
run  2: start   309.3 ms (in-process   299.9 ms)  footprint  119.2 MiB  rss  158.8 MiB  tree  119.2 MiB / 1 proc
run  3: start   290.3 ms (in-process   281.1 ms)  footprint  119.1 MiB  rss  158.8 MiB  tree  119.1 MiB / 1 proc
run  4: start   307.0 ms (in-process   298.0 ms)  footprint  118.9 MiB  rss  158.5 MiB  tree  118.9 MiB / 1 proc
run  5: start   311.6 ms (in-process   302.5 ms)  footprint  118.9 MiB  rss  158.5 MiB  tree  118.9 MiB / 1 proc
run  6: start   312.6 ms (in-process   303.4 ms)  footprint  119.0 MiB  rss  158.6 MiB  tree  119.0 MiB / 1 proc
run  7: start   288.8 ms (in-process   279.2 ms)  footprint  119.4 MiB  rss  159.0 MiB  tree  119.4 MiB / 1 proc
run  8: start   284.4 ms (in-process   275.7 ms)  footprint  119.1 MiB  rss  158.7 MiB  tree  119.1 MiB / 1 proc
run  9: start   299.3 ms (in-process   290.0 ms)  footprint  119.3 MiB  rss  158.9 MiB  tree  119.3 MiB / 1 proc
run 10: start   302.0 ms (in-process   292.7 ms)  footprint  119.1 MiB  rss  158.7 MiB  tree  119.1 MiB / 1 proc
run 11: start   295.3 ms (in-process   285.7 ms)  footprint  119.3 MiB  rss  158.9 MiB  tree  119.3 MiB / 1 proc
run 12: start   291.7 ms (in-process   282.5 ms)  footprint  119.2 MiB  rss  158.8 MiB  tree  119.2 MiB / 1 proc
run 13: start   277.6 ms (in-process   269.1 ms)  footprint  119.3 MiB  rss  158.9 MiB  tree  119.3 MiB / 1 proc
run 14: start   321.2 ms (in-process   312.0 ms)  footprint  119.7 MiB  rss  159.3 MiB  tree  119.7 MiB / 1 proc
run 15: start   308.3 ms (in-process   298.5 ms)  footprint  119.2 MiB  rss  158.8 MiB  tree  119.2 MiB / 1 proc
run 16: start   297.9 ms (in-process   289.4 ms)  footprint  119.1 MiB  rss  158.7 MiB  tree  119.1 MiB / 1 proc
run 17: start   298.7 ms (in-process   289.7 ms)  footprint  119.1 MiB  rss  158.7 MiB  tree  119.1 MiB / 1 proc
run 18: start   291.2 ms (in-process   282.3 ms)  footprint  119.1 MiB  rss  158.7 MiB  tree  119.1 MiB / 1 proc
run 19: start   309.3 ms (in-process   300.3 ms)  footprint  119.2 MiB  rss  158.8 MiB  tree  119.2 MiB / 1 proc
run 20: start   292.4 ms (in-process   283.5 ms)  footprint  119.3 MiB  rss  158.8 MiB  tree  119.3 MiB / 1 proc

| label | runs | start median ms | start p95 ms | first-run ms | in-process median ms | footprint median MiB | footprint max MiB | RSS median MiB | tree footprint median MiB |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| r2r-fluent | 20 | 298.7 | 321.2 | 1099.9 | 289.7 | 119.2 | 120.0 | 158.8 | 119.2 |
```

## aot-fluent

```text
run  1: start  1050.7 ms (in-process  1044.2 ms)  footprint   77.3 MiB  rss  105.3 MiB  tree   77.3 MiB / 1 proc
run  2: start   183.0 ms (in-process   180.7 ms)  footprint   77.1 MiB  rss  105.0 MiB  tree   77.1 MiB / 1 proc
run  3: start   201.8 ms (in-process   199.2 ms)  footprint   76.9 MiB  rss  105.0 MiB  tree   76.9 MiB / 1 proc
run  4: start   191.9 ms (in-process   189.5 ms)  footprint   77.2 MiB  rss  105.2 MiB  tree   77.2 MiB / 1 proc
run  5: start   206.6 ms (in-process   204.0 ms)  footprint   77.2 MiB  rss  105.2 MiB  tree   77.2 MiB / 1 proc
run  6: start   203.3 ms (in-process   200.8 ms)  footprint   77.3 MiB  rss  105.3 MiB  tree   77.3 MiB / 1 proc
run  7: start   202.7 ms (in-process   200.2 ms)  footprint   77.0 MiB  rss  105.0 MiB  tree   77.0 MiB / 1 proc
run  8: start   192.2 ms (in-process   189.7 ms)  footprint   77.1 MiB  rss  105.2 MiB  tree   77.1 MiB / 1 proc
run  9: start   247.7 ms (in-process   245.1 ms)  footprint   77.4 MiB  rss  105.5 MiB  tree   77.4 MiB / 1 proc
run 10: start   220.0 ms (in-process   217.2 ms)  footprint   77.5 MiB  rss  105.5 MiB  tree   77.5 MiB / 1 proc
run 11: start   201.3 ms (in-process   198.6 ms)  footprint   76.8 MiB  rss  104.9 MiB  tree   76.8 MiB / 1 proc
run 12: start   204.9 ms (in-process   202.3 ms)  footprint   77.2 MiB  rss  105.2 MiB  tree   77.2 MiB / 1 proc
run 13: start   202.3 ms (in-process   199.8 ms)  footprint   77.1 MiB  rss  105.1 MiB  tree   77.1 MiB / 1 proc
run 14: start   232.7 ms (in-process   230.1 ms)  footprint   77.7 MiB  rss  105.7 MiB  tree   77.7 MiB / 1 proc
run 15: start   452.3 ms (in-process   449.5 ms)  footprint   77.4 MiB  rss  105.4 MiB  tree   77.4 MiB / 1 proc
run 16: start   203.8 ms (in-process   201.2 ms)  footprint   77.0 MiB  rss  105.1 MiB  tree   77.0 MiB / 1 proc
run 17: start   204.0 ms (in-process   201.5 ms)  footprint   77.0 MiB  rss  105.1 MiB  tree   77.0 MiB / 1 proc
run 18: start   194.1 ms (in-process   191.8 ms)  footprint   76.9 MiB  rss  104.9 MiB  tree   76.9 MiB / 1 proc
run 19: start   195.9 ms (in-process   193.4 ms)  footprint   76.8 MiB  rss  104.8 MiB  tree   76.8 MiB / 1 proc
run 20: start   207.4 ms (in-process   204.7 ms)  footprint   77.0 MiB  rss  105.1 MiB  tree   77.0 MiB / 1 proc

| label | runs | start median ms | start p95 ms | first-run ms | in-process median ms | footprint median MiB | footprint max MiB | RSS median MiB | tree footprint median MiB |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| aot-fluent | 20 | 203.3 | 452.3 | 1050.7 | 200.8 | 77.1 | 77.7 | 105.1 | 77.1 |
```

## aot-simple

```text
run  1: start   199.9 ms (in-process   193.5 ms)  footprint   77.1 MiB  rss  105.2 MiB  tree   77.1 MiB / 1 proc
run  2: start   209.8 ms (in-process   207.3 ms)  footprint   77.0 MiB  rss  105.0 MiB  tree   77.0 MiB / 1 proc
run  3: start   206.1 ms (in-process   203.7 ms)  footprint   76.9 MiB  rss  105.1 MiB  tree   76.9 MiB / 1 proc
run  4: start   219.3 ms (in-process   216.6 ms)  footprint   77.2 MiB  rss  105.3 MiB  tree   77.2 MiB / 1 proc
run  5: start   211.1 ms (in-process   208.6 ms)  footprint   76.9 MiB  rss  105.1 MiB  tree   76.9 MiB / 1 proc
run  6: start   194.3 ms (in-process   192.0 ms)  footprint   76.9 MiB  rss  105.1 MiB  tree   76.9 MiB / 1 proc
run  7: start   196.0 ms (in-process   193.6 ms)  footprint   77.1 MiB  rss  105.3 MiB  tree   77.1 MiB / 1 proc
run  8: start   199.3 ms (in-process   196.9 ms)  footprint   77.0 MiB  rss  105.2 MiB  tree   77.0 MiB / 1 proc
run  9: start   219.4 ms (in-process   216.7 ms)  footprint   77.4 MiB  rss  105.5 MiB  tree   77.4 MiB / 1 proc
run 10: start   202.7 ms (in-process   200.2 ms)  footprint   76.9 MiB  rss  105.1 MiB  tree   76.9 MiB / 1 proc
run 11: start   205.2 ms (in-process   202.6 ms)  footprint   76.9 MiB  rss  105.1 MiB  tree   76.9 MiB / 1 proc
run 12: start   199.5 ms (in-process   197.1 ms)  footprint   76.8 MiB  rss  104.9 MiB  tree   76.8 MiB / 1 proc
run 13: start   203.7 ms (in-process   200.7 ms)  footprint   79.3 MiB  rss  110.2 MiB  tree   79.3 MiB / 1 proc
run 14: start   231.3 ms (in-process   228.3 ms)  footprint   78.8 MiB  rss  109.5 MiB  tree   78.8 MiB / 1 proc
run 15: start   225.0 ms (in-process   222.5 ms)  footprint   78.9 MiB  rss  109.7 MiB  tree   78.9 MiB / 1 proc
run 16: start   236.1 ms (in-process   233.2 ms)  footprint   79.4 MiB  rss  110.2 MiB  tree   79.4 MiB / 1 proc
run 17: start   224.2 ms (in-process   221.1 ms)  footprint   79.8 MiB  rss  110.6 MiB  tree   79.8 MiB / 1 proc
run 18: start   260.2 ms (in-process   257.3 ms)  footprint   79.6 MiB  rss  110.4 MiB  tree   79.6 MiB / 1 proc
run 19: start   226.1 ms (in-process   223.2 ms)  footprint   79.7 MiB  rss  110.5 MiB  tree   79.7 MiB / 1 proc
run 20: start   243.6 ms (in-process   240.5 ms)  footprint   80.0 MiB  rss  110.9 MiB  tree   80.0 MiB / 1 proc

| label | runs | start median ms | start p95 ms | first-run ms | in-process median ms | footprint median MiB | footprint max MiB | RSS median MiB | tree footprint median MiB |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| aot-simple | 20 | 209.8 | 243.6 | 199.9 | 207.3 | 77.1 | 80.0 | 105.3 | 77.1 |
```

## idle CPU jit-fluent

```text
| label | settle ms | window ms | CPU % of one core (tree) | CPU % (root) | footprint MiB |
|---|---:|---:|---:|---:|---:|
| jit-fluent | 10000 | 60000 | 0.055 | 0.055 | 125.7 |
```

## idle CPU aot-fluent

```text
| label | settle ms | window ms | CPU % of one core (tree) | CPU % (root) | footprint MiB |
|---|---:|---:|---:|---:|---:|
| aot-fluent | 10000 | 60000 | 0.090 | 0.090 | 79.3 |
```

## footprint(1) cross-check (aot-fluent, single launch, 6 s settle)

```text
Gerris.Proto.Desktop [70153]: 64-bit    Footprint: 80 MB (16384 bytes per page)
  80 MB      27 MB       142 MB       8825    TOTAL
    phys_footprint: 80 MB
    phys_footprint_peak: 406 MB
```
