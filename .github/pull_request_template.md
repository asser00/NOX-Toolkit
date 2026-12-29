## Summary

<!-- Briefly describe what this PR does and why. -->

Fixes #(issue number, if applicable)

## Type of Change

- [ ] Bug fix (non-breaking change that fixes an issue)
- [ ] New feature (non-breaking change that adds functionality)
- [ ] UI / UX organization or improvement
- [ ] Performance or safety improvement
- [ ] Documentation / Community files
- [ ] CI / Build / Packaging

## Edition(s) Affected

- [ ] Windows Flagship Edition (`src/NOXtuner.App` / `src/NOXtuner.Core`)
- [ ] Cross-Platform Edition (`src/NOXtuner.Desktop` / `src/NOXtuner.CrossPlatform`)
- [ ] Tests / Docs / Workflows only

## How Was This Tested?

<!-- Describe the builds, tests, or manual verification you ran. -->

- [ ] `dotnet build NOXtuner.sln -c Debug -p:Platform=x64` passes with 0 errors
- [ ] `dotnet test tests/NOXtuner.Tests/NOXtuner.Tests.csproj -c Debug -p:Platform=x64` passes
- [ ] Cross-platform build/tests verified (if applicable)

## Safety & Quality Checklist

- [ ] Anti-cheat safe (zero game DLL injection)
- [ ] Hardware safety limits preserved (no overvolting, safe fan floor/override, auto-restore on exit)
- [ ] System changes are reversible and protect critical OS/audio/driver/anti-cheat processes
- [ ] No hardcoded secrets, tokens, or personal paths
- [ ] Documentation / Help text updated if UI or behavior changed
