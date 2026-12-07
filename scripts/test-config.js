// Resolves and validates the D365FO test configuration for repository test scripts.
// Never falls back to the active Visual Studio/registry configuration, which may point at a real project's repository.
const fs = require('fs');
const path = require('path');

const DEFAULT_CONFIG_NAME = 'XvsDemo___10.0.2790.108.json';

function fail(reason) {
    const xppConfigDir = path.join(process.env.LOCALAPPDATA || '%LOCALAPPDATA%', 'Microsoft', 'Dynamics365', 'XPPConfig');
    const expected = path.join(xppConfigDir, DEFAULT_CONFIG_NAME);
    console.error(
        `FATAL: Refusing to run test script against a non-test or client configuration.\n` +
        `  Reason: ${reason}\n` +
        `  Set XPP_TEST_CONFIG to the isolated test configuration (${expected}).`
    );
    process.exit(2);
}

function resolveTestConfig(explicitArg) {
    const xppConfigDir = path.join(process.env.LOCALAPPDATA || '', 'Microsoft', 'Dynamics365', 'XPPConfig');
    const raw = (explicitArg && String(explicitArg).trim())
        || (process.env.XPP_TEST_CONFIG && process.env.XPP_TEST_CONFIG.trim())
        || path.join(xppConfigDir, DEFAULT_CONFIG_NAME);

    let configPath = raw;
    if (!fs.existsSync(configPath) && path.basename(raw) === raw) {
        const inXppConfig = path.join(xppConfigDir, raw);
        if (fs.existsSync(inXppConfig)) {
            configPath = inXppConfig;
        }
    }
    configPath = path.resolve(configPath);

    if (!fs.existsSync(configPath)) {
        fail(`Configuration file not found: ${configPath}`);
    }

    let parsed;
    try {
        parsed = JSON.parse(fs.readFileSync(configPath, 'utf8').replace(/^\uFEFF/, ''));
    } catch (err) {
        fail(`Invalid JSON in configuration file ${configPath}: ${err.message}`);
    }

    const rawStore = typeof parsed?.ModelStoreFolder === 'string' ? parsed.ModelStoreFolder.trim() : '';
    const modelStoreFolder = rawStore.replace(/[\\/]+$/, '');
    if (!modelStoreFolder) {
        fail(`${configPath} does not define a valid ModelStoreFolder.`);
    }

    const storeFolderName = path.basename(modelStoreFolder).toLowerCase();
    if (process.env.XPP_ALLOW_CUSTOM_TEST_STORE !== '1' && !storeFolderName.startsWith('customxppmetadata')) {
        fail(
            `${configPath} points ModelStoreFolder to '${modelStoreFolder}' ` +
            `(basename '${path.basename(modelStoreFolder)}' does not start with 'CustomXppMetadata').`
        );
    }

    const descriptorPath = path.join(modelStoreFolder, 'testcust', 'Descriptor', 'testcust.xml');
    if (!fs.existsSync(descriptorPath)) {
        fail(`${configPath} has ModelStoreFolder '${modelStoreFolder}', which does not contain test model descriptor '${descriptorPath}'.`);
    }

    return configPath;
}

module.exports = { resolveTestConfig };
