import assert from 'node:assert/strict';
import { cpSync, mkdtempSync, readdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import languageService from 'vscode-json-languageservice';
import { checkSchema, defaultsDefinitions, examples, guideExamples, json, kindOf, kinds, read, root, schema, uri } from './fixtures.mjs';

const { getLanguageService, TextDocument } = languageService;

function editor(folder) {
    const allowed = new Set([uri(join(folder, 'config/schema.json')), ...kinds.map(k => uri(schema(folder, k)))]);
    const service = getLanguageService({
        workspaceContext: { resolveRelativePath: (path, base) => new URL(path, base).href },
        schemaRequestService: async url => {
            assert(allowed.has(new URL(url).href), 'Unexpected schema request');
            return read(new URL(url));
        }
    });
    const settings = json(join(folder, '.vscode/settings.json'));
    service.configure({
        validate: true,
        schemas: settings['json.schemas'].map(({ fileMatch, url }) => ({
            fileMatch, uri: uri(join(folder, url)), folderUri: uri(folder)
        }))
    });
    return (path, text) => {
        const document = TextDocument.create(uri(path), 'json', 1, text);
        const parsed = service.parseJSONDocument(document);
        return {
            schemas: service.getLanguageStatus(document, parsed).schemas.map(url => new URL(url).href),
            diagnostics: () => service.doValidation(document, parsed),
            complete: () => service.doComplete(document, document.positionAt(text.indexOf('|')), parsed)
        };
    };
}

function checkPublic(value) {
    // Limit literal headers and secret references in shipped material to known placeholders.
    for (const header of value.auth?.headers ?? []) {
        if (header.value !== undefined) assert(['portal', 'public'].includes(header.value));
        else assert(header.secretFile === 'search_token');
    }
    if (value.proxy) assert(['proxy_secret', 'east_proxy_secret'].includes(value.proxy.clientSecretFile)
        || value.proxy.clientSecretEnv === 'EXAMPLE_ENTRA_PROXY_SECRET');
    assert(!value.auth?.clientSecret);
    assert(!/-----BEGIN |Bearer [^"\s]|seeded-|password=/i.test(JSON.stringify(value)));
}

test('every shipped example selects exactly its local kind and validates offline', async () => {
    const open = editor(root);
    for (const file of readdirSync(examples, { recursive: true }).filter(f => f.endsWith('.json'))) {
        const path = join(examples, file);
        const doc = open(path, read(path));
        assert.deepEqual(doc.schemas, [uri(schema(root, kindOf(file)))], file);
        assert.deepEqual(await doc.diagnostics(), [], file);
        checkSchema(file, json(path));
        checkPublic(json(path));
    }
    for (const [file, value] of guideExamples()) {
        checkSchema(file, value);
        checkPublic(value);
        assert.deepEqual(await open(join(examples, file), JSON.stringify(value)).diagnostics(), []);
    }
});

const probes = [
    ['defaults.json', '{|}', ['callbackOrigin', 'backendSession'], { callbackOrigin: 'https://auth.example.org/path' }],
    ['defaults.json', '{"limits":{|}}', ['operationTimeout', 'maxTools'], { limits: { maxPages: 0 } }],
    ['backends/search.json', '{"hooks":{|}}', ['before', 'after'], { hooks: { before: 'http://example.org' } }],
    ['backends/search.json', '{"auth":{"mode":|}}', ['"headers"', '"relay"', '"oauth"'], { code: 'bad__code' }],
    ['policies/internal.json', '{"kind":|}', ['"delegated"', '"workload"'], { kind: 'application' }],
    ['portals/east.json', '{"backends":[{|}]}', ['name','connection','tools'], { backends: [{ name: 'search', prefix: 'bad_' }] }],
    ['portals/east.json', '{"backends":[{"connection":{|}}]}', ['id','names','allNames','allowCreate'], { backends: [{name:'issues', connection:{id:'test'}}] }],
    ['portals/east.json', '{"directApplications":{"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa":{|}}}', ['displayName'],
        { directApplications: { 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa': { displayName: '  ' } } }],
    ['portals/east.json', '{"clients":{|}}', ['registered','allowRegistration'], { origin: 'https://east.example.org/path' }],
    ['shared/entra/corporate.json', '{"proxy":{|}}', ['clientSecretFile','clientSecretEnv'], { proxy: {} }],
    ['shared/clients/codex.json', '{|}', ['clientId','redirectUris'], { redirectUris: [] }],
    ['shared/auth/issues.json', '{|}', ['mode'], { use: 'missing' }],
    ['shared/identities.json', '{|}', ['tenants','applications','groups'], { tenants: { proxy:'x' } }]
];

test('completion, field help and diagnostics follow copied graphs and new files', async t => {
    const copy = mkdtempSync(join(tmpdir(), 'operator graph '));
    t.after(() => rmSync(copy, { recursive: true }));
    cpSync(join(root, '.vscode/settings.json'), join(copy, '.vscode/settings.json'));
    for (const file of ['schema.json', ...kinds.map(k => k + '.schema.json')])
        cpSync(join(root, 'config', file), join(copy, 'config', file));
    cpSync(examples, join(copy, 'graph'), { recursive: true });

    for (const [folder, graph] of [[root, examples], [copy, join(copy, 'graph')]]) {
        const open = editor(folder);
        for (const [file, snippet, choices, invalid] of probes) {
            const original = json(join(graph, file));
            const fresh = kindOf(file) === 'identities' ? 'new/identities.json' : file.includes('/') ? file.replace(/[^/]+$/, 'new.json') : 'new/defaults.json';
            const collisions = defaultsDefinitions(graph).filter(([name]) => kindOf(name) === kindOf(file));
            for (const [name, value] of [[file, original], [fresh, original], ...collisions]) {
                const path = join(graph, name);
                const doc = open(path, JSON.stringify(value));
                assert.deepEqual(doc.schemas, [uri(schema(folder, kindOf(file)))]);
                assert.deepEqual(await doc.diagnostics(), []);
                const result = await open(path, snippet).complete();
                for (const choice of choices) assert(result.items.some(item => item.label === choice), choice);
                const fields = await open(path, '{|}').complete();
                assert(fields.items.some(field => field.label === 'version') === (kindOf(file) === 'defaults'));
                assert.equal(fields.items.some(field => field.label === 'trustedProxies'), false);
                assert.equal(fields.items.some(field => field.label === 'id'), false);
                for (const field of fields.items) assert(field.documentation, field.label);
                for (const patch of [invalid, { unexpected: true }, { version: 2 }]) {
                    const errors = await open(path, JSON.stringify({ ...value, ...patch })).diagnostics();
                    assert(errors.length > 0, name + ' accepted ' + JSON.stringify(patch));
                }
            }
        }
    }
});

test('completion and validation respect header, registration and caller choices', async () => {
    const open = editor(root);

    async function check(file, snippet, allowed, forbidden, valid, invalid) {
        const path = join(examples, file);
        const { items } = await open(path, snippet).complete();
        for (const name of allowed)
            assert(items.some(item => item.label === name && item.documentation), snippet + ' needs ' + name);
        for (const name of forbidden)
            assert(!items.some(item => item.label === name), snippet + ' suggested ' + name);
        const value = JSON.parse(JSON.stringify({ ...json(path), ...valid }));
        checkSchema(file, value);
        assert.deepEqual(await open(path, JSON.stringify(value)).diagnostics(), []);
        for (const patch of invalid) {
            const bad = { ...value, ...patch };
            checkSchema(file, bad, false);
            assert((await open(path, JSON.stringify(bad)).diagnostics()).length > 0, snippet);
        }
    }

    const headers = header => ({ auth: { mode: 'headers', headers: [header] } });
    const header = fields => '{"auth":{"mode":"headers","headers":[{' + fields + ',|}]}}';
    for (const name of ['Authorization', 'X-API-KEY', 'api-key']) {
        await check('backends/search.json', header('"name":"' + name + '"'), ['secretFile'], ['value'],
            headers({ name, secretFile: 'search_token' }), [headers({ name, value: 'public' })]);
    }
    const literal = headers({ name: 'X-Workspace', value: 'public' });
    const secret = headers({ name: 'X-Workspace', secretFile: 'search_token' });
    await check('backends/search.json', header('"name":"X-Workspace"'), ['value', 'secretFile'], [], literal,
        [headers({ name: 'X-Workspace', value: 'public', secretFile: 'search_token' })]);
    await check('backends/search.json', header('"name":"X-Workspace","value":"public"'), [], ['secretFile'], literal, []);
    await check('backends/search.json', header('"name":"X-Workspace","secretFile":"search_token"'), [], ['value'], secret, []);

    const oauth = json(join(examples, 'backends/issues.json')).auth;
    const options = await open(join(examples, 'backends/issues.json'),
        '{"auth":{"mode":"oauth","registration":|}}').complete();
    for (const [registration, credentials, forbidden] of [
        ['dynamic', {}, ['clientId', 'clientSecretFile']],
        ['clientMetadata', { clientId: 'https://example.org/client' }, ['clientSecretFile']],
        ['preRegistered', { clientId: 'client', clientSecretFile: 'search_token' }, []]
    ]) {
        assert(options.items.some(item => item.label === JSON.stringify(registration)), registration);
        const snippet = '{"auth":{"mode":"oauth","registration":"' + registration + '",|}}';
        const auth = { ...oauth, registration, ...credentials };
        await check('backends/issues.json', snippet, ['issuer', 'scopes', ...Object.keys(credentials)], forbidden,
            { auth }, forbidden.map(field => ({ auth: { ...auth, [field]: 'search_token' } })));
    }

    const delegated = json(join(examples, 'policies/internal.json'));
    const application = { kind: 'workload', tenants: delegated.tenants, anyRole: ['Read'], requiredScopes: undefined };
    await check('policies/internal.json', '{"kind":"workload",|}', ['tenants', 'anyRole'], ['requiredScopes'],
        application, [{ ...application, requiredScopes: ['Read'] }]);
    await check('policies/internal.json', '{"kind":"delegated",|}', ['requiredScopes', 'anyRole'], [],
        delegated, [{ requiredScopes: [] }]);
});
