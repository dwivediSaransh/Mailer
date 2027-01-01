'use strict';

const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');

const OUTPUT = 'dist/mailer-portal';
const fail = (message) => { throw new Error(message); };
const requireCondition = (condition, message) => { if (!condition) fail(message); };
const readJson = (file) => {
    const stat = fs.lstatSync(file);
    requireCondition(stat.isFile() && !stat.isSymbolicLink(), 'Unsafe or missing JSON file: ' + file);
    return JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''));
};
const own = (object, key) => Object.prototype.hasOwnProperty.call(object, key);
const record = (value) => value !== null && typeof value === 'object' && !Array.isArray(value);

function lstatIfPresent(file) {
    try { return fs.lstatSync(file); }
    catch (error) {
        if (error.code === 'ENOENT') return null;
        throw error;
    }
}

// Check each existing component rather than resolving and trusting a symlink.
function assertPlainDirectoryChain(directory, allowMissing = false) {
    const absolute = path.resolve(directory);
    const parsed = path.parse(absolute);
    let current = parsed.root;
    for (const segment of absolute.slice(parsed.root.length).split(path.sep).filter(Boolean)) {
        current = path.join(current, segment);
        const stat = lstatIfPresent(current);
        if (!stat && allowMissing) continue;
        requireCondition(stat && stat.isDirectory() && !stat.isSymbolicLink(),
            'Expected a real directory, not a link or non-directory: ' + current);
    }
    return absolute;
}

function assertOutputTree(directory) {
    const stat = lstatIfPresent(directory);
    if (!stat) return;
    requireCondition(stat.isDirectory() && !stat.isSymbolicLink(),
        'Build output must be a real directory: ' + directory);
    for (const name of fs.readdirSync(directory)) {
        const child = path.join(directory, name);
        const entry = fs.lstatSync(child);
        requireCondition(!entry.isSymbolicLink() && (entry.isDirectory() || entry.isFile()),
            'Unsafe link or nonregular object inside build output: ' + child);
        if (entry.isDirectory()) assertOutputTree(child);
    }
}

function verifyOutput(portal, angular) {
    requireCondition(record(angular?.projects) &&
        Object.keys(angular.projects).length === 1 &&
        own(angular.projects, 'mailer-portal'), 'Expected the single mailer-portal Angular project.');
    const project = angular.projects['mailer-portal'];
    requireCondition(!own(project, 'targets'), 'Unexpected alternative Angular targets configuration.');
    const build = project.architect?.build;
    requireCondition(build?.builder === '@angular/build:application',
        'Unexpected Angular build target.');
    requireCondition(build.options?.outputPath === OUTPUT,
        'Angular build outputPath must be exactly ' + OUTPUT + '.');
    for (const config of Object.values(build.configurations ?? {})) {
        requireCondition(record(config), 'Invalid Angular build configuration.');
        if (own(config, 'outputPath')) {
            requireCondition(config.outputPath === OUTPUT,
                'Angular build configuration overrides the fixed outputPath.');
        }
    }
    const root = assertPlainDirectoryChain(portal);
    const output = path.join(root, 'dist', 'mailer-portal');
    requireCondition(path.relative(root, output) === path.join('dist', 'mailer-portal'),
        'Output directory must be strictly inside the portal dist directory.');
    assertPlainDirectoryChain(output, true);
    assertOutputTree(output);
    return output;
}

function validateLock(portal) {
    const pkg = readJson(path.join(portal, 'package.json'));
    const locked = readJson(path.join(portal, 'package-lock.json'));
    const installed = readJson(path.join(portal, 'node_modules', '.package-lock.json'));
    requireCondition(locked.lockfileVersion === 3 && installed.lockfileVersion === 3,
        'Expected npm lockfile version 3 in both lockfiles.');
    requireCondition(record(locked.packages) && record(installed.packages) &&
        record(locked.packages['']), 'Invalid npm package metadata.');
    const root = locked.packages[''];
    requireCondition(locked.name === pkg.name && root.name === pkg.name && installed.name === pkg.name &&
        locked.version === pkg.version && root.version === pkg.version && installed.version === pkg.version,
        'package.json identity does not match both lockfiles.');
    for (const section of ['dependencies', 'devDependencies', 'optionalDependencies', 'peerDependencies', 'engines']) {
        assert.deepStrictEqual(root[section] ?? {}, pkg[section] ?? {},
            'package-lock root ' + section + ' does not match package.json.');
    }
    const physical = new Set();
    const scanModules = (directory, prefix) => {
        assertPlainDirectoryChain(directory);
        const addPackage = (packagePath, key) => {
            assertPlainDirectoryChain(packagePath);
            const actual = readJson(path.join(packagePath, 'package.json'));
            requireCondition(own(installed.packages, key), 'Installed package is absent from hidden lock: ' + key);
            requireCondition(actual.version === installed.packages[key].version, 'Installed package version mismatch: ' + key);
            physical.add(key);
            const nested = path.join(packagePath, 'node_modules');
            if (lstatIfPresent(nested)) scanModules(nested, key + '/node_modules/');
        };
        for (const name of fs.readdirSync(directory)) {
            // npm's metadata, .bin shims, and cache are not package entries.
            if (name.startsWith('.')) continue;
            const child = path.join(directory, name);
            if (name.startsWith('@')) {
                assertPlainDirectoryChain(child);
                for (const scopedName of fs.readdirSync(child)) {
                    addPackage(path.join(child, scopedName), prefix + name + '/' + scopedName);
                }
            } else {
                addPackage(child, prefix + name);
            }
        }
    };
    scanModules(path.join(portal, 'node_modules'), 'node_modules/');
    for (const [key, entry] of Object.entries(installed.packages)) {
        requireCondition(key && physical.has(key) && own(locked.packages, key),
            'Hidden-lock package is missing on disk or absent from canonical lock: ' + key);
        const expected = locked.packages[key];
        for (const field of ['version', 'resolved', 'integrity']) {
            requireCondition(typeof expected[field] === 'string' && expected[field].length > 0 &&
                entry[field] === expected[field], 'Installed lock mismatch for ' + key + ': ' + field);
        }
    }
    requireCondition(physical.size > 0, 'No locked packages are installed.');
    for (const [key, entry] of Object.entries(locked.packages)) {
        // npm legitimately omits optional platform-specific packages.
        if (key && entry.optional !== true) {
            requireCondition(physical.has(key), 'Required locked package is not installed: ' + key);
        }
    }
    return pkg;
}

function verifyPreflight(portal) {
    assertPlainDirectoryChain(portal);
    for (const file of ['package.json', 'package-lock.json', 'angular.json']) {
        const stat = fs.lstatSync(path.join(portal, file));
        requireCondition(stat.isFile() && !stat.isSymbolicLink(), 'Unsafe or missing portal file: ' + file);
    }
    assertPlainDirectoryChain(path.join(portal, 'node_modules'));
    const hidden = fs.lstatSync(path.join(portal, 'node_modules', '.package-lock.json'));
    requireCondition(hidden.isFile() && !hidden.isSymbolicLink(), 'Unsafe installed npm lock.');
    verifyOutput(portal, readJson(path.join(portal, 'angular.json')));
    const pkg = validateLock(portal);
    requireCondition(pkg.scripts?.build === 'ng build' && pkg.scripts?.test === 'ng test --watch=false',
        'Portal npm build/test entry points are not the canonical locked commands.');
}

function verifyReport(report) {
    requireCondition(record(report) && report.success === true, 'Report must explicitly declare success=true.');
    const fields = ['numTotalTests', 'numPassedTests', 'numFailedTests', 'numPendingTests', 'numTodoTests',
        'numTotalTestSuites', 'numPassedTestSuites', 'numFailedTestSuites', 'numPendingTestSuites'];
    for (const field of fields) {
        requireCondition(Number.isSafeInteger(report[field]) && report[field] >= 0,
            'Missing or invalid nonnegative integer count: ' + field);
    }
    requireCondition(report.numTotalTests > 0 && report.numPassedTests === report.numTotalTests &&
        report.numFailedTests === 0 && report.numPendingTests === 0 && report.numTodoTests === 0,
        'Every reported test must execute and pass.');
    requireCondition(report.numTotalTestSuites > 0 &&
        report.numPassedTestSuites === report.numTotalTestSuites &&
        report.numFailedTestSuites === 0 && report.numPendingTestSuites === 0,
        'Every reported suite must execute and pass.');
    requireCondition(Array.isArray(report.testResults) && report.testResults.length > 0,
        'Report must contain testResults.');
    const fileNames = new Set();
    let assertionCount = 0;
    let suiteCount = 0;
    // Vitest 4's numTotalTestSuites counts the file suite plus nested describe
    // suites. Its testResults array contains files, not individual suites.
    for (const file of report.testResults) {
        requireCondition(record(file) && typeof file.name === 'string' && file.name.trim() &&
            !fileNames.has(file.name) && file.status === 'passed' &&
            Array.isArray(file.assertionResults) && file.assertionResults.length > 0 &&
            (file.message === undefined || file.message === ''),
            'Invalid, repeated, nonpassing, or empty test file result.');
        fileNames.add(file.name);
        const prefixes = new Set();
        for (const assertion of file.assertionResults) {
            requireCondition(record(assertion) && assertion.status === 'passed' &&
                Array.isArray(assertion.failureMessages) && assertion.failureMessages.length === 0 &&
                Array.isArray(assertion.ancestorTitles) &&
                assertion.ancestorTitles.every(title => typeof title === 'string'),
                'Invalid or nonpassing test assertion.');
            assertionCount += 1;
            for (let depth = 1; depth <= assertion.ancestorTitles.length; depth++) {
                prefixes.add(JSON.stringify(assertion.ancestorTitles.slice(0, depth)));
            }
        }
        // Vitest's ancestorTitles describes nested describe suites only; the
        // implicit file suite is counted separately even for direct tests.
        suiteCount += 1 + prefixes.size;
    }
    requireCondition(assertionCount === report.numTotalTests,
        'Reported test total does not equal actual assertion count.');
    requireCondition(suiteCount === report.numTotalTestSuites,
        'Reported suite total does not equal file and nested suite evidence.');
}

function verifyUnusedReport(file) {
    const absolute = path.resolve(file);
    assertPlainDirectoryChain(path.dirname(absolute));
    requireCondition(lstatIfPresent(absolute) === null, 'Report path already exists: ' + absolute);
}

module.exports = { verifyOutput, verifyPreflight, verifyReport, verifyUnusedReport };
if (require.main === module) {
    try {
        const [mode, input, ...extra] = process.argv.slice(2);
        requireCondition(input && extra.length === 0, 'Expected one input path.');
        if (mode === 'preflight') verifyPreflight(input);
        else if (mode === 'report') verifyReport(readJson(input));
        else if (mode === 'unused-report') verifyUnusedReport(input);
        else fail('Unknown portal evidence verification mode.');
    } catch (error) {
        console.error(error.message);
        process.exitCode = 1;
    }
}
