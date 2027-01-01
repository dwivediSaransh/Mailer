'use strict';

const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');
const { verifyOutput, verifyPreflight, verifyReport, verifyUnusedReport } =
    require('../verify-portal-evidence.cjs');

function fixture(t) {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'mailer-portal-verify-test-'));
    t.after(() => fs.rmSync(root, { recursive: true, force: true }));
    const portal = path.join(root, 'apps', 'mailer');
    const modules = path.join(portal, 'node_modules');
    const installedPackage = path.join(modules, 'example-package');
    fs.mkdirSync(installedPackage, { recursive: true });
    fs.mkdirSync(path.join(portal, 'src'));
    const sentinel = path.join(portal, 'src', 'keep.txt');
    fs.writeFileSync(sentinel, 'source must survive');
    const pkg = {
        name: 'mailer-portal', version: '0.1.0', engines: { node: '>=1.0.0' },
        scripts: { build: 'ng build', test: 'ng test --watch=false' },
        dependencies: { 'example-package': '1.0.0' }
    };
    const entry = { version: '1.0.0', integrity: 'sha512-fixture-integrity', resolved: 'https://example.invalid/package.tgz' };
    const locked = {
        name: pkg.name, version: pkg.version, lockfileVersion: 3,
        packages: {
            '': { name: pkg.name, version: pkg.version, engines: pkg.engines, dependencies: pkg.dependencies },
            'node_modules/example-package': entry,
            'node_modules/optional-platform': { ...entry, optional: true }
        }
    };
    const installed = {
        name: pkg.name, version: pkg.version, lockfileVersion: 3,
        packages: { 'node_modules/example-package': { ...entry } }
    };
    const angular = {
        projects: { 'mailer-portal': { architect: { build: {
            builder: '@angular/build:application',
            options: { outputPath: 'dist/mailer-portal' },
            configurations: { production: { optimization: true } }
        } } } }
    };
    const writeJson = (file, value) => fs.writeFileSync(file, JSON.stringify(value));
    writeJson(path.join(portal, 'package.json'), pkg);
    writeJson(path.join(portal, 'package-lock.json'), locked);
    writeJson(path.join(modules, '.package-lock.json'), installed);
    writeJson(path.join(installedPackage, 'package.json'), { name: 'example-package', version: '1.0.0' });
    writeJson(path.join(portal, 'angular.json'), angular);
    return { root, portal, modules, installedPackage, sentinel, pkg, locked, installed, angular, writeJson };
}

function validReport() {
    const assertion = { status: 'passed', failureMessages: [], ancestorTitles: ['nested'] };
    return {
        success: true, numTotalTests: 2, numPassedTests: 2, numFailedTests: 0,
        numPendingTests: 0, numTodoTests: 0, numTotalTestSuites: 2,
        numPassedTestSuites: 2, numFailedTestSuites: 0, numPendingTestSuites: 0,
        testResults: [{ name: 'file.spec.ts', status: 'passed', message: '',
            assertionResults: [assertion, { ...assertion }] }]
    };
}

test('accepts exact locked layout, including legitimately absent optional platform dependency', t => {
    const f = fixture(t);
    assert.doesNotThrow(() => verifyPreflight(f.portal));
});

for (const bad of ['src', 'dist', '..', '../outside', 'dist/../src', '/tmp/outside', 'C:\\source', { base: 'dist/mailer-portal' }]) {
    test('rejects noncanonical output path ' + JSON.stringify(bad), t => {
        const f = fixture(t);
        f.angular.projects['mailer-portal'].architect.build.options.outputPath = bad;
        assert.throws(() => verifyOutput(f.portal, f.angular), /outputPath/);
        assert.equal(fs.readFileSync(f.sentinel, 'utf8'), 'source must survive');
    });
}

test('rejects configuration-specific output overrides', t => {
    const f = fixture(t);
    f.angular.projects['mailer-portal'].architect.build.configurations.production.outputPath = 'src';
    assert.throws(() => verifyOutput(f.portal, f.angular), /overrides/);
});

for (const location of ['dist', 'dist/mailer-portal', 'dist/mailer-portal/nested-link']) {
    test('rejects symlink or junction at ' + location, t => {
        const f = fixture(t);
        const link = path.join(f.portal, location);
        fs.mkdirSync(path.dirname(link), { recursive: true });
        fs.symlinkSync(path.dirname(f.sentinel), link, process.platform === 'win32' ? 'junction' : 'dir');
        assert.throws(() => verifyOutput(f.portal, f.angular), /link|real directory/);
        assert.equal(fs.readFileSync(f.sentinel, 'utf8'), 'source must survive');
    });
}

test('rejects stale installed metadata, canonical root drift, missing and extraneous packages', t => {
    const f = fixture(t);
    const hidden = path.join(f.modules, '.package-lock.json');
    const lock = path.join(f.portal, 'package-lock.json');
    const packageFile = path.join(f.installedPackage, 'package.json');
    f.installed.packages['node_modules/example-package'].integrity = 'sha512-other';
    f.writeJson(hidden, f.installed);
    assert.throws(() => verifyPreflight(f.portal), /integrity/);
    f.installed.packages['node_modules/example-package'] = { ...f.locked.packages['node_modules/example-package'] };
    f.writeJson(hidden, f.installed);
    f.writeJson(packageFile, { version: '9.0.0' });
    assert.throws(() => verifyPreflight(f.portal), /version mismatch/);
    f.writeJson(packageFile, { version: '1.0.0' });
    f.locked.packages[''].dependencies['example-package'] = '2.0.0';
    f.writeJson(lock, f.locked);
    assert.throws(() => verifyPreflight(f.portal), /root dependencies/);
    f.locked.packages[''].dependencies['example-package'] = '1.0.0';
    f.writeJson(lock, f.locked);
    f.locked.packages['node_modules/optional-platform'].optional = false;
    f.writeJson(lock, f.locked);
    assert.throws(() => verifyPreflight(f.portal), /Required locked package/);
    f.locked.packages['node_modules/optional-platform'].optional = true;
    f.writeJson(lock, f.locked);
    const extra = path.join(f.modules, 'extraneous');
    fs.mkdirSync(extra);
    f.writeJson(path.join(extra, 'package.json'), { version: '1.0.0' });
    assert.throws(() => verifyPreflight(f.portal), /absent from hidden lock/);
});

test('refuses an existing report path rather than deleting it', t => {
    const f = fixture(t);
    assert.throws(() => verifyUnusedReport(f.sentinel), /already exists/);
    assert.equal(fs.readFileSync(f.sentinel, 'utf8'), 'source must survive');
    assert.doesNotThrow(() => verifyUnusedReport(path.join(f.root, 'new-report.json')));
});

test('accepts actual nested-suite Vitest count semantics', () => {
    assert.doesNotThrow(() => verifyReport(validReport()));
});

test('reconciles the real Vitest file-root and describe-only ancestor report shape', () => {
    const assertionCounts = [6, 3, 2, 2, 2, 4];
    const report = validReport();
    report.numTotalTests = report.numPassedTests = 19;
    report.numTotalTestSuites = report.numPassedTestSuites = 12;
    report.testResults = assertionCounts.map((assertionCount, index) => ({
        name: 'fixture-' + index + '.spec.ts',
        status: 'passed', message: '',
        assertionResults: Array.from({ length: assertionCount }, () => ({
            status: 'passed', failureMessages: [], ancestorTitles: ['describe ' + index]
        }))
    }));
    assert.doesNotThrow(() => verifyReport(report));
    report.numTotalTestSuites = report.numPassedTestSuites = 6;
    assert.throws(() => verifyReport(report), /suite total/);
});

test('direct tests with no describe ancestor still require one file suite', () => {
    const report = validReport();
    report.numTotalTestSuites = report.numPassedTestSuites = 1;
    for (const assertion of report.testResults[0].assertionResults) assertion.ancestorTitles = [];
    assert.doesNotThrow(() => verifyReport(report));
    report.numTotalTestSuites = report.numPassedTestSuites = 2;
    assert.throws(() => verifyReport(report), /suite total/);
});

test('rejects missing, invented, fractional, skipped and incomplete test counts', () => {
    const mutate = [
        r => { delete r.numTodoTests; },
        r => { r.numTotalTests = 2.5; },
        r => { r.numTotalTests = '2'; },
        r => { r.success = 'true'; },
        r => { r.numTotalTests = r.numPassedTests = 999; },
        r => { r.numTotalTestSuites = r.numPassedTestSuites = 99; },
        r => { r.numPendingTests = 1; },
        r => { r.testResults[0].assertionResults = []; },
        r => { r.testResults[0].assertionResults[0].status = 'skipped'; },
        r => { r.testResults[0].assertionResults[0].failureMessages = ['error']; },
        r => { r.testResults.push(r.testResults[0]); }
    ];
    for (const apply of mutate) {
        const report = validReport();
        apply(report);
        assert.throws(() => verifyReport(report));
    }
});

function quote(value) { return "'" + value.replace(/'/g, "''") + "'"; }
function invokePortal(f, reportPath, buildCode, testCode, options = {}) {
    const script = path.join(__dirname, '..', 'verify-portal.ps1');
    const buildScript = path.join(f.root, 'build-fixture.cjs');
    const testScript = path.join(f.root, 'test-fixture.cjs');
    fs.writeFileSync(buildScript, buildCode);
    fs.writeFileSync(testScript, testCode);
    const command = [
        '& ' + quote(script), '-RepoRoot ' + quote(options.repoRoot ?? f.root),
        '-NodePath ' + quote(process.execPath), '-LogPath ' + quote(options.logPath ?? path.join(f.root, 'verify.log')),
        '-TestResultPath ' + quote(options.reportPath ?? reportPath),
        '-BuildCommand @(' + [process.execPath, buildScript].map(quote).join(',') + ')',
        '-TestCommand @(' + [process.execPath, testScript].map(quote).join(',') + ')'
    ].join(' ');
    const pwsh = process.platform === 'win32' ? 'powershell.exe' : 'pwsh';
    const result = spawnSync(pwsh, ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
        '-Command', command], { encoding: 'utf8', timeout: 40_000, cwd: options.cwd ?? f.root });
    assert.ifError(result.error);
    return result;
}

test('PowerShell gate rejects unsafe Angular output before either command and preserves source', t => {
    const f = fixture(t);
    f.angular.projects['mailer-portal'].architect.build.options.outputPath = 'src';
    f.writeJson(path.join(f.portal, 'angular.json'), f.angular);
    const marker = path.join(f.root, 'unexpected-run');
    const code = 'require(' + JSON.stringify('node:fs') + ').writeFileSync(' + JSON.stringify(marker) + ', "ran")';
    const result = invokePortal(f, path.join(f.root, 'report.json'), code, code);
    assert.equal(result.status, 1, result.stdout + result.stderr);
    assert.equal(fs.existsSync(marker), false);
    assert.equal(fs.readFileSync(f.sentinel, 'utf8'), 'source must survive');
});

test('PowerShell gate runs valid synthetic commands, removes only stale fixed dist output and verifies report', t => {
    const f = fixture(t);
    const output = path.join(f.portal, 'dist', 'mailer-portal');
    fs.mkdirSync(output, { recursive: true });
    const stale = path.join(output, 'stale.txt');
    fs.writeFileSync(stale, 'old output');
    const reportPath = path.join(f.root, 'result.json');
    const buildCode = 'const fs=require("node:fs"); const p=' + JSON.stringify(output) +
        ';fs.mkdirSync(p,{recursive:true});fs.writeFileSync(p+"/index.html","index");fs.writeFileSync(p+"/main.js","bundle");';
    const reportCode = 'require("node:fs").writeFileSync(' + JSON.stringify(reportPath) +
        ',' + JSON.stringify(JSON.stringify(validReport())) + ');';
    const result = invokePortal(f, reportPath, buildCode, reportCode);
    assert.equal(result.status, 0, result.stdout + result.stderr);
    assert.equal(fs.existsSync(stale), false);
    assert.equal(fs.readFileSync(f.sentinel, 'utf8'), 'source must survive');
});

test('PowerShell anchors relative repo, report and log paths to caller cwd before entering portal', t => {
    const f = fixture(t);
    const cwd = path.dirname(f.root);
    const relativeRoot = path.relative(cwd, f.root);
    const reportPath = path.join(f.root, 'relative-result.json');
    const logPath = path.join(f.root, 'relative-verify.log');
    const buildCode = 'const fs=require("node:fs");fs.mkdirSync("dist/mailer-portal",{recursive:true});' +
        'fs.writeFileSync("dist/mailer-portal/index.html","index");' +
        'fs.writeFileSync("dist/mailer-portal/main.js","bundle");';
    // The test fixture writes precisely to the path the caller specified,
    // relative to the invocation's cwd, not apps/mailer.
    const reportCode = 'require("node:fs").writeFileSync(' + JSON.stringify(reportPath) +
        ',' + JSON.stringify(JSON.stringify(validReport())) + ');';
    const result = invokePortal(f, reportPath, buildCode, reportCode, {
        cwd,
        repoRoot: relativeRoot,
        logPath: path.join(relativeRoot, 'relative-verify.log'),
        reportPath: path.join(relativeRoot, 'relative-result.json')
    });
    assert.equal(result.status, 0, result.stdout + result.stderr);
    assert.equal(fs.existsSync(reportPath), true);
    assert.equal(fs.existsSync(logPath), true);
    assert.equal(fs.existsSync(path.join(f.portal, 'relative-result.json')), false);
    assert.equal(fs.existsSync(path.join(f.portal, 'relative-verify.log')), false);
});
