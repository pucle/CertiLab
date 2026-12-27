import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';

const webRoot = path.resolve(import.meta.dirname, '..');
const require = createRequire(import.meta.url);

// 1. Run native Node test suite for officeHost
console.log('=== [1/2] node --test src/utils/__tests__/officeHost.test.mjs ===');
execFileSync(process.execPath, ['--test', 'src/utils/__tests__/officeHost.test.mjs'], {
  cwd: webRoot,
  stdio: 'inherit',
});

// 2. Compile & run TypeScript unit test src/utils/quizState.test.ts using existing tsc (zero extra deps)
console.log('=== [2/2] quizState.test.ts (via tsc + node) ===');
const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'certilab-web-test-'));
try {
  const tscBin = path.join(webRoot, 'node_modules', 'typescript', 'bin', 'tsc');
  execFileSync(
    process.execPath,
    [
      tscBin,
      '--module', 'CommonJS',
      '--target', 'ES2020',
      '--esModuleInterop',
      '--skipLibCheck',
      '--outDir', tmpDir,
      path.join(webRoot, 'src', 'utils', 'quizState.ts'),
      path.join(webRoot, 'src', 'utils', 'quizState.test.ts'),
    ],
    { cwd: webRoot, stdio: 'inherit' },
  );

  const modPath = path.join(tmpDir, 'quizState.test.js');
  const mod = require(modPath);
  if (typeof mod.runQuizStateTests !== 'function') {
    throw new Error('runQuizStateTests export not found in quizState.test.ts');
  }
  mod.runQuizStateTests();
  console.log('ok - runQuizStateTests (5 assertion groups passed)');
} finally {
  fs.rmSync(tmpDir, { recursive: true, force: true });
}
