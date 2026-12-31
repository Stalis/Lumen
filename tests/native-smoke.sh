#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
cli="$root/src/Lumen.Compiler.CLI/bin/Release/net11.0/Lumen.Compiler.CLI.dll"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
cd "$work"

dotnet "$cli" build "$root/examples/01_basics.lumen"
[[ "$(./build/01_basics)" == "$(dotnet "$cli" run "$root/examples/01_basics.lumen")" ]]

printf 'let a: i32 = 2147483647\nprint(a + 1)\n' > overflow.lumen
printf 'let a: i32 = 1\nlet b: i32 = 0\nprint(a / b)\n' > zero.lumen
for case in overflow zero; do
    dotnet "$cli" build "$case.lumen"
    if "./build/$case" > native.out 2>&1; then echo "Expected $case to fail" >&2; exit 1; fi
    if dotnet "$cli" run "$case.lumen" > interpreted.out 2>&1; then echo "Expected interpreter $case to fail" >&2; exit 1; fi
    if [[ "$case" == overflow ]]; then code=LUM2001; else code=LUM2002; fi
    grep -q "$code" native.out
    grep -q "$code" interpreted.out
done
printf 'let a = [1, 2]\nprint(a[0])\n' > unsupported.lumen
if dotnet "$cli" build unsupported.lumen > unsupported.out 2>&1; then
    echo 'Expected unsupported program to fail' >&2; exit 1
fi
grep -q LUM3001 unsupported.out
