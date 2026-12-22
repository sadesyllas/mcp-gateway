import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { cpSync, mkdtempSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { checkSchema, defaultsDefinitions, examples, guideExamples, json, root } from './fixtures.mjs';

const host = join(root, 'src/Hosts/MCPGateway.Portal.Host/bin/Release/net11.0/MCPGateway.Portal.Host.dll');

function fixture(t) {
    const temp = mkdtempSync(join(tmpdir(), 'schema-'));
    t.after(() => rmSync(temp, { recursive: true }));
    const graph = join(temp, 'graph');
    const secrets = join(temp, 'secrets');
    cpSync(examples, graph, { recursive: true });
    // Reuse the local fixture generator on a fresh directory, never a deployment profile.
    execFileSync('python3', ['-B', '-c',
        'import sys, pathlib, local_https; local_https.prepare_credentials(pathlib.Path(sys.argv[1]))', secrets],
        { cwd: join(root, 'scripts') });
    const seed = 'seeded-schema-test';
    for (const name of ['proxy_secret', 'entra_proxy_secret', 'east_proxy_secret', 'search_token'])
        writeFileSync(join(secrets, name), seed);
    writeFileSync(join(secrets, 'oauth_database'), 'Host=unused.invalid;Password=' + seed);

    function validate(label, valid, directory = graph, diagnostic = /^(defaults|portals|policies|backends|oauth)\b/) {
        const { status, stdout, stderr } = spawnSync('dotnet', [
            host, '--validate', '--ConfigDirectory', directory, '--SecretDirectory', secrets
        ], { cwd: temp, encoding: 'utf8' });
        const output = stdout + stderr;
        assert(!output.includes(seed) && !output.includes(temp) && !output.includes('PRIVATE KEY'), label);
        assert.equal(status, valid ? 0 : 1, label);
        if (valid) assert.match(stdout, /MCPGateway configuration valid/);
        else assert.match(stderr, diagnostic, label);
        return stdout;
    }

    function compare(file, value, valid, label = file) {
        checkSchema(file, value, valid);
        const target = join(graph, file);
        writeFileSync(target, JSON.stringify(value));
        validate(label, valid);
        cpSync(join(examples, file), target);
    }
    return { graph, secrets, validate, compare };
}

test('validate both graphs, each standalone backend and guide fragments in context', t => {
    const { graph, validate, compare } = fixture(t);
    validate('default', true);
    const local = join(graph, 'local');
    validate('local', true, local);
    const portal = join(local, 'portals/cloudflare-mcp.json');
    for (const id of ['cloudflare', 'atlassian']) {
        const backend = join(local, 'backends', id + '.json');
        cpSync(join(graph, id, id + '.json'), backend);
        const value = { ...json(portal), backends: [id] };
        checkSchema('portals/cloudflare-mcp.json', value);
        writeFileSync(portal, JSON.stringify(value));
        const hash = id === 'cloudflare' ? '87c63625eca58aae8dcdaed647b9f5f2dee9f27d0ae35f58901fa90953a85715'
            : '0cd98a7b927ac1d455c46a8be02ae09a4eaf2af3c76ea44abefef9b406fe2143';
        const common = 'https://auth.mcpgateway.test/signin-backend';
        const output = validate(id, true, local);
        assert(output.includes(id + ' with advertised response iss: ' + common + '\n'));
        assert(output.includes(id + ' otherwise: ' + common + '/' + hash + '\n'));
        rmSync(backend);
    }
    for (const [file, value] of guideExamples()) compare(file, value, true);
    for (const [file, value] of defaultsDefinitions(graph)) {
        checkSchema(file, value);
        writeFileSync(join(graph, file), JSON.stringify(value));
    }
    validate('definitions named defaults', true);
});

test('the shared Compose and OpenShift graph loads with named mappings', t => {
    const { graph, validate } = fixture(t);
    const delivery = join(graph, 'local');
    for (const file of ['defaults.json', 'portals/cloudflare-mcp.json']) {
        const source = join(root, 'deploy/graph', file);
        checkSchema(file, json(source));
        cpSync(source, join(delivery, file));
    }
    cpSync(join(graph, 'cloudflare/cloudflare.json'), join(delivery, 'backends/cloudflare.json'));
    validate('delivery', true, delivery);
});

test('graph-only failures reject safely', t => {
    const { graph, secrets, validate } = fixture(t);
    const defaults = join(graph, 'defaults.json');
    writeFileSync(defaults, '{"version":1,"version":1}');
    validate('duplicate', false, graph, /duplicate property/);
    cpSync(join(examples, 'defaults.json'), defaults);
    const original = join(graph, 'policies/engineering.json');
    const renamed = join(graph, 'policies/other.json');
    renameSync(original, renamed);
    validate('filename mismatch', false, graph, /filename mismatch/);
    rmSync(renamed);
    validate('unresolved policy', false, graph, /unresolved reference/);
    cpSync(join(examples, 'policies/engineering.json'), original);
    rmSync(join(secrets, 'search_token'));
    validate('missing secret', false, graph, /secret is unavailable/);
});

test('draft 2020-12 and startup agree on shared structural constraints', t => {
    const { compare } = fixture(t);
    const defaults = 'defaults.json';
    const backend = 'backends/search.json';
    const policy = 'policies/internal.json';
    const portal = 'portals/east.json';
    for (const file of [defaults, backend, policy, portal]) {
        const value = json(join(examples, file));
        compare(file, { ...value, version: 2 }, false);
        compare(file, { ...value, extra: true }, false);
        compare(file, { ...value, version: undefined }, false);
        compare(file, { ...value, version: null }, false);
        compare(file, json(join(examples, file === defaults ? backend : defaults)), false);
    }
    compare(defaults, { version: 1, callbackOrigin: 'https://auth.example.org' }, true);
    for (const callbackOrigin of [null, 'http://auth.example.org', 'https://auth.example.org/path', 'https://*.example.org'])
        compare(defaults, { version: 1, callbackOrigin }, false);
    compare(defaults, { version: 1, openIddictRetention: '14.00:00:00' }, true);
    for (const openIddictRetention of ['00:00:00', '14', 'bad', 14])
        compare(defaults, { version: 1, openIddictRetention }, false);
    const settings = (fields, valid) => compare(defaults, { version: 1, settings: fields }, valid, JSON.stringify(fields));
    compare(defaults, { version: 1, $schema: './schema.json' }, false);
    compare(defaults, { version: 1, trustedProxies: ['*'] }, false);
    compare(defaults, { version: 1, trustedProxies: ['127.0.0.1', '2001:db8::1'] }, true);
    for (const [name, max] of Object.entries({
        maxPages: 2147483647, maxBytes: 2147483647, maxTools: 2147483647,
        maxContinuationRounds: 32, maxRequestedInputs: 256
    })) {
        for (const value of [0, 1, max, max + 1, 1.5])
            settings({ [name]: value }, value === 1 || value === max);
    }
    settings({ timeout: '00:00:00.0000001', allow: [], deny: [] }, true);
    settings({ timeout: '00:00:00' }, false);
    settings({ maxSessionTime: '24:00:00' }, false);
    settings({ storageTtl: null }, false);
    settings({ allow: ['a', 'a'] }, false);
    const search = json(join(examples, backend));
    compare(backend, { ...search, settings: { maxContinuationRounds: 33 } }, false);
    compare(backend, { ...search, settings: { maxRequestedInputs: 256 } }, true);
    const oauth = json(join(examples, 'backends/issues.json')).auth;
    for (const auth of [
        { ...oauth, clientId: 'mixed' }, { ...oauth, headers: search.auth.headers },
        { ...oauth, registration: 'preRegistered' },
        { ...oauth, registration: 'clientMetadata', clientId: 'no-url' },
        { mode: 'opaqueHeaderRelay', mappings: [] },
        { mode: 'fixedHeaders', headers: [{ name: 'Authorization', value: 'public' }] },
        { mode: 'fixedHeaders', headers: [{ name: 'X-Test', secret: 'search_token', value: 'public' }] }
    ]) compare(backend, { ...search, auth }, false, auth.mode);
    compare(backend, { ...search, auth: { ...oauth, registration: 'preRegistered', clientId: 'client', clientSecret: 'search_token' } }, true);
    compare(backend, { ...search, auth: { ...oauth, registration: 'clientMetadata', clientId: 'https://example.org/client' } }, true);
    const internal = json(join(examples, policy));
    const rule = internal.anyOf[0];
    const application = { kind: 'application', tenants: rule.tenants, anyRole: ['Read'] };
    for (const invalid of [
        { ...rule, tenants: [] }, { ...rule, audiences: [] }, { ...rule, requiredScopes: undefined },
        { ...application, requiredScopes: ['Read'] }, { ...application, anyRole: undefined }
    ]) compare(policy, { ...internal, anyOf: [invalid] }, false);
    compare(policy, { ...internal, anyOf: [application] }, true);
    const east = json(join(examples, portal));
    compare(portal, { ...east, origin: 'https://east.example.org/path' }, false);
    compare(portal, { ...east, hosts: [] }, false);
    compare(portal, { ...east, backends: [] }, true);
});


test('portal mappings share structural constraints and loader-only graph checks', t => {
    const { graph, compare, validate } = fixture(t);
    const file = 'portals/east.json';
    const portal = json(join(graph, file));
    const mapping = { backend: 'issues' };
    compare(file, { ...portal, backends: ['issues', { ...mapping, connection: 'work', prefix: 'office' },
        { ...mapping, connection: 'Work', prefix: 'office2' }] }, true);
    for (const fields of [{}, { allow: [], deny: [] }, { prefix: 'foo_A', allow: ['search'], deny: ['search'] }])
        compare(file, { ...portal, backends: ['search', { ...mapping, ...fields }] }, true);
    for (const entry of [null, 1, {}, { backend: null }, ...[
        { prefix: null }, { prefix: 'a__b' }, { prefix: 'a_' }, { prefix: '_a' }, { prefix: 'x'.repeat(65) },
        { deny: null }, { allow: null }, { allow: [null] }, { allow: ['a', 'a'] }, { deny: ['bad name'] },
        { endpoint: 'https://other.example.org' }, { auth: {} }, { allowAll: true }, { settings: {} },
        { connection: null }, { connection: 'bad.id' }, { connection: 'x'.repeat(65) }, { allowPrivate: true }, { unknown: false }
    ].map(fields => ({ ...mapping, ...fields }))])
        compare(file, { ...portal, backends: [entry] }, false, JSON.stringify(entry));
    for (const backends of [[{ backend: 'none' }], ['issues', { ...mapping, prefix: 'different' }],
        [{ backend: 'search', connection: 'default' }],
        ['issues', { ...mapping, connection: 'default', prefix: 'work' }],
        ['issues', { ...mapping, connection: 'work', prefix: 'ISSUE' }],
        [{ ...mapping, connection: 'work' }, { ...mapping, connection: 'work', prefix: 'other' }],
        ['search', { ...mapping, prefix: 'FIND' }], [{ backend: 'search', prefix: 's' }, { ...mapping, prefix: 's' }]]) {
        const value = { ...portal, backends };
        checkSchema(file, value);
        writeFileSync(join(graph, file), JSON.stringify(value));
        validate(JSON.stringify(backends), false);
    }
    writeFileSync(join(graph, file), JSON.stringify({ ...portal, backends: [mapping] })
        .replace('"backend":"issues"', '"backend":"issues","backend":"search"'));
    validate('duplicate mapping field', false, graph, /duplicate property/);
});

test('selectable mappings require explicit eligibility, compatible OAuth and a creation limit', t => {
    const { graph, validate } = fixture(t);
    const local = join(graph, 'local');
    const portal = 'portals/cloudflare-mcp.json';
    const backend = 'backends/issues.json';
    const source = file => json(join(graph, 'selectable', file));
    const write = (file, value, structural = true) => {
        checkSchema(file, value, structural);
        writeFileSync(join(local, file), JSON.stringify(value));
    };
    write(portal, source(portal));
    write(backend, source(backend));
    validate('selectable', true, local);
    for (const limit of [undefined, 0, -1, 1.5, 2147483648]) {
        write(backend, { ...source(backend), maxUserConnections: limit }, limit === undefined);
        validate('creation needs a positive cap', false, local);
    }
    write(backend, source(backend));
    const [first, second] = source(portal).backends;
    for (const choice of [{}, { allNames:true }, { id:'a' }, { id:'a', allNames:false },
        { id:'a', names:[] }, { id:'a', names:['bad name'] }, { id:'a', names:['a'], allNames:true }]) {
        write(portal, { ...source(portal), backends:[{...first, choice}] }, false);
        validate('invalid choice', false, local);
    }
    write(portal, { ...source(portal), backends:[{ ...first, connection:'work' }] }, false);
    validate('fixed and selectable', false, local);
    for (const other of [{...second, choice:first.choice}, {...second, prefix:'issue'}]) {
        write(portal, { ...source(portal), backends:[first, other] });
        validate('duplicate ID or prefix', false, local);
    }
    write(portal, { ...source(portal), oauth:undefined });
    validate('no interactive portal', false, local);
    write(portal, source(portal));
    const auth = { mode:'fixedHeaders', headers:[{name:'X-Workspace', value:'public'}] };
    for (const maxUserConnections of [undefined, 1]) {
        write(backend, { ...source(backend), auth, maxUserConnections }, maxUserConnections === undefined);
        validate('header mode', false, local);
    }
});

test('direct application names are optional, local and keyed by unique application GUIDs', t => {
    const { compare, validate, graph } = fixture(t);
    const file = 'portals/east.json';
    const portal = json(join(examples, file));
    const key = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
    const label = { displayName: 'Build <desk>' };
    delete portal.directApplications;
    compare(file, portal, true);
    for (const [id, value] of [['bad', label], ['00000000-0000-0000-0000-000000000000', label],
        ['+1234567-aaaa-4aaa-8aaa-aaaaaaaaaaaa', label], ['0x111111-aaaa-4aaa-8aaa-aaaaaaaaaaaa', label],
        [key, {}], [key, { displayName: '' }], [key, { displayName: '   ' }], [key, { displayName: '\uFEFF' }],
        [key, { displayName: ' \uFEFF ' }], [key, { ...label, unknown: true }]]) {
        compare(file, { ...portal, directApplications: { [id]: value } }, false);
    }
    const other = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb';
    const pair = { ...portal, directApplications: { [key]: label, [other]: label } };
    compare(file, pair, true);
    compare(file, { ...portal, directApplications: { [key.toUpperCase()]: label } }, true);
    for (const duplicate of [key, key.toUpperCase()]) {
        writeFileSync(join(graph, file), JSON.stringify(pair).replace(other, duplicate));
        validate('duplicate GUID', false);
    }
});

test('hooks are optional and restricted to trusted backend definitions', t => {
    const { compare, validate, graph } = fixture(t);
    const file = 'backends/search.json';
    const target = join(graph, file);
    const search = json(target);
    for (const stage of ['before', 'after', 'both'])
        compare(file, json(join(graph, 'hooks', stage, file)), true);
    const before = 'https://policy.example.org/check';
    const hooks = { before };
    for (const bad of [null, {}, false, { before: null }, { after: 4 }, { before, extra: true },
        { before: 'http://example.org' }, { after: before + '?secret' }, { before: 'https://user@example.org' }])
        compare(file, { ...search, hooks: bad }, false);
    for (const [path, patch] of [['defaults.json', { hooks }], ['portals/east.json', { hooks }],
        ['portals/east.json', { backends: [{ backend: 'search', hooks }] }], [file, { settings: { hooks } }]])
        compare(path, { ...json(join(graph, path)), ...patch }, false);
    for (const stage of ['before', 'after']) {
        for (const host of ['127.0.0.1', '169.254.169.254', 'metadata.google.internal', '10.0.1.1']) {
            for (const allowPrivate of [false, true]) {
                const modified = { ...search, allowPrivate, hooks: { ...hooks, [stage]: 'https://' + host } };
                writeFileSync(target, JSON.stringify(modified));
                validate(stage, allowPrivate && host === '10.0.1.1');
            }
        }
        writeFileSync(target, JSON.stringify({ ...search, hooks: { [stage]: before } })
            .replace('{"' + stage + '":', '{"' + stage + '":"https://other.example.org","' + stage + '":'));
        validate(stage, false, graph, /duplicate property/);
    }
});
