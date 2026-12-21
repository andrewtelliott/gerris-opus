# G-182 follow-up: compound members follow the breakpoint store

Validation required: a breakpoint added after a compound start reaches every member's adapter.

## What was built and where

- `src/Gerris.Debugging/CompoundLaunch.cs`: `StartCompoundAsync(compound, configurations, BreakpointStore store, ct)`. Each member starts through the same path as a single store-following start. The snapshot overload is unchanged and delegates to a shared private core.
- Compound members previously received only a static breakpoint snapshot, so breakpoints added after the launch never reached them.

## Tests

- `StartCompoundAsync_BreakpointAddedAfterStart_ReachesEveryMembersAdapter`: both members start with the store, then a breakpoint is added; both adapters receive `setBreakpoints` for `/work/main.c` line 7.
- The existing compound test with a literal `null` breakpoints argument now casts it to `IReadOnlyList<SourceBreakpoints>?` (overload resolution), with no change in what it asserts.

Targeted filter: `FullyQualifiedName~CompoundLaunchTests`
