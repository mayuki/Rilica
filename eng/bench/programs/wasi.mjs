// Runs a program of WebAssembly that was linked for WASI on Node.js, with a directory of the host as its root
// (eng/bench/programs.sh, the subject `node`).
//
//   node wasi.mjs DIRECTORY PROGRAM.wasm [ARGUMENTS]...
import { readFile } from 'node:fs/promises';
import { WASI } from 'node:wasi';

const [directory, program, ...programArguments] = process.argv.slice(2);
const wasi = new WASI({
    version: 'preview1',
    args: [program, ...programArguments],
    env: process.env,
    preopens: { '/': directory },
    returnOnExit: true,
});

const module = await WebAssembly.compile(await readFile(program));
const instance = await WebAssembly.instantiate(module, wasi.getImportObject());
process.exitCode = wasi.start(instance);
