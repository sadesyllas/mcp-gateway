import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { basename, dirname, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import Ajv2020 from 'ajv/dist/2020.js';

export const root = fileURLToPath(new URL('../../', import.meta.url));
export const examples = join(root, 'config/examples');
export const read = path => readFileSync(path, 'utf8');
export const json = path => JSON.parse(read(path));
export const uri = path => pathToFileURL(path).href;
export const kinds = ['defaults', 'backend', 'policy', 'portal', 'identities', 'entra', 'client', 'auth'];
export const schema = (folder, kind) => join(folder, 'config', kind + '.schema.json');

// Only preloaded schemas and Ajv's built-in draft vocabulary can resolve.
// "format" is an annotation in 2020-12. Patterns carry the structural checks.
const ajv = new Ajv2020({ strictTypes: false, validateFormats: false });
const base = join(root, 'config/schema.json');
ajv.addSchema(json(base), uri(base));
const validators = new Map();
for (const kind of kinds) {
    const path = schema(root, kind);
    const entry = json(path);
    assert.equal(entry.$ref, './schema.json#/$defs/' + kind);
    ajv.addSchema(entry, uri(path));
    validators.set(kind, ajv.getSchema(uri(path)));
}
ajv.getSchema(uri(base));

export function kindOf(file) {
    if (['atlassian/atlassian.json', 'cloudflare/cloudflare.json'].includes(file)) return 'backend';
    const kind = { backends: 'backend', policies: 'policy', portals: 'portal', clients: 'client', entra: 'entra', auth: 'auth' }[basename(dirname(file))];
    if (kind) return kind;
    if (basename(file) === 'identities.json') return 'identities';
    assert.equal(basename(file), 'defaults.json', 'Unclassified example ' + file);
    return 'defaults';
}

export function checkSchema(file, value, valid = true) {
    const validate = validators.get(kindOf(file));
    assert.equal(validate(value), valid, file + ' ' + ajv.errorsText(validate.errors));
}

// "defaults" is also a legal definition ID. Use distinct authorities and tool codes
// so the graph can contain all three alongside the original examples.
export function defaultsDefinitions(graph) {
    const id = 'defaults';
    const host = 'defaults.example.org';
    return [
        ['backends/defaults.json', { ...json(join(graph, 'backends/search.json')), code: id }],
        ['policies/defaults.json', { ...json(join(graph, 'policies/internal.json')) }],
        ['portals/defaults.json', {
            ...json(join(graph, 'portals/east.json')), hosts: [host], origin: 'https://' + host,
            policies: [id], backends: [{name:id}]
        }]
    ];
}

// Fail closed when a guide adds a block without an explicit insertion point.
export function guideExamples() {
    const docs = readdirSync(join(root, 'docs'), { recursive: true })
        .filter(path => path.endsWith('.md')).map(path => join('docs', path));
    const blocks = new Map();
    for (const file of ['README.md', ...docs]) {
        const matches = read(join(root, file)).matchAll(/^ *```json\s*\n([\s\S]*?)^ *```/gmi);
        for (const [, body] of matches) {
            assert(!blocks.has(file), 'Classify additional JSON in ' + file);
            blocks.set(file, JSON.parse(body));
        }
    }
    assert.deepEqual([...blocks.keys()].sort(),
        ['README.md', 'docs/client-verification.md', 'docs/configuration.md', 'docs/interactive.md']);
    const backend = json(join(examples, 'backends/search.json'));
    backend.auth = blocks.get('docs/configuration.md');
    const entra = { ...json(join(examples, 'entra/east.json')), ...blocks.get('docs/interactive.md') };
    const clients = Object.entries(blocks.get('docs/client-verification.md')).map(([id, value]) => ['clients/' + id + '.json', value]);
    const mapped = { ...json(join(examples, 'portals/east.json')), ...blocks.get('README.md') };
    const portal = { ...mapped, oauth: true, clients: {registered: ['claude','codex','python']} };
    return [['portals/east.json', mapped], ['backends/search.json', backend], ['entra/east.json', entra], ...clients, ['portals/east.json', portal]];
}
