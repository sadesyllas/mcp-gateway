import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { cpSync, mkdirSync, mkdtempSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { checkSchema, defaultsDefinitions, examples, guideExamples, json, read, root } from './fixtures.mjs';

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
    for (const name of ['proxy_secret', 'entra_proxy_secret', 'east_proxy_secret', 'search_token', 'issues_client_secret'])
        writeFileSync(join(secrets, name), seed);
    writeFileSync(join(secrets, 'oauth_database'), 'Host=unused.invalid;Password=' + seed);

    function validate(label, valid, directory = graph, diagnostic = /^(defaults|portals|policies|backends|oauth|auth|clients|entra|identities)\b/) {
        const { status, stdout, stderr } = spawnSync('dotnet', [
            host, '--validate', '--ConfigDirectory', directory, '--SecretDirectory', secrets
        ], { cwd: temp, encoding: 'utf8', env: { ...process.env, EXAMPLE_ENTRA_PROXY_SECRET: seed } });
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
        const value = { ...json(portal), backends: [{name:id}] };
        checkSchema('portals/cloudflare-mcp.json', value);
        writeFileSync(portal, JSON.stringify(value));
        const hash = id === 'cloudflare' ? '87c63625eca58aae8dcdaed647b9f5f2dee9f27d0ae35f58901fa90953a85715'
            : '0cd98a7b927ac1d455c46a8be02ae09a4eaf2af3c76ea44abefef9b406fe2143';
        const common = 'https://auth.mcpgateway.test/signin-backend';
        const output = validate(id, true, local);
        assert(output.includes(id + ' with advertised response iss: ' + common + '\n'));
        assert(output.includes(id + ' otherwise: ' + common + '/' + hash + '\n'));
        if (id === 'cloudflare') {
            const trial = read(join(root, 'docs/cloudflare.md')).match(/Before validation, add `([^`]+)` at the root/);
            const expiry = { ...json(backend), ...JSON.parse('{' + trial[1] + '}') };
            assert.equal(expiry.backendSession.storageTtl, '10m');
            checkSchema('backends/cloudflare.json', expiry);
            writeFileSync(backend, JSON.stringify(expiry));
            validate('Cloudflare expiry trial', true, local);
            delete expiry.auth.issuer;
            writeFileSync(backend, JSON.stringify(expiry));
            const discovered = validate('implicit issuer', true, local);
            assert(discovered.includes(id + ' with advertised response iss: ' + common + '\n'));
            assert(discovered.includes(id + ' otherwise: issuer-specific path determined during discovery\n'));
            assert(!discovered.includes(common + '/'));
        }
        rmSync(backend);
    }
    const shared = join(graph, 'shared');
    const both = validate('Engineering and Partners', true, shared);
    assert.match(both, /signin-entra\/organizations/);
    assert.match(both, /signin-entra\/11111111-1111-4111-8111-111111111111/);
    rmSync(join(shared, 'portals/partners.json'));
    assert.match(validate('Engineering', true, shared), /signin-entra\n/);
    mkdirSync(join(graph, 'clients'));
    for (const [file, value] of guideExamples()) {
        checkSchema(file, value);
        writeFileSync(join(graph, file), JSON.stringify(value));
        validate(file, true);
    }
    cpSync(join(examples,'portals/east.json'), join(graph,'portals/east.json'));
    for (const [file, value] of defaultsDefinitions(graph)) {
        checkSchema(file, value);
        writeFileSync(join(graph, file), JSON.stringify(value));
    }
    validate('definitions named defaults', true);
});

test('the shared Compose and OpenShift graph loads with named mappings', t => {
    const { graph, validate } = fixture(t);
    const delivery = join(graph, 'local');
    for (const file of ['defaults.json', 'portals/cloudflare-mcp.json', 'entra/local.json', 'clients/cli.json']) {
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
    const renamed = join(graph, 'policies/Other.json');
    renameSync(original, renamed);
    validate('filename mismatch', false, graph, /kebab-case/);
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
        if (file === defaults) compare(file, { ...value, version: undefined }, false);
        compare(file, { ...value, version: null }, false);
        compare(file, json(join(examples, file === defaults ? backend : defaults)), false);
    }
    compare(defaults, { version: 1, callbackOrigin: 'https://auth.example.org' }, true);
    for (const callbackOrigin of [null, 'http://auth.example.org', 'https://auth.example.org/path', 'https://*.example.org'])
        compare(defaults, { version: 1, callbackOrigin }, false);
    for (const patch of [{openIddictRetention:'14d'}, {trustedProxies:[]}, {settings:{}}, {$schema:'./schema.json'}])
        compare(defaults, { version: 1, ...patch }, false);
    for (const [name, max] of Object.entries({
        maxPages: 2147483647, maxTools: 2147483647, maxRounds: 32, maxInputs: 256
    })) {
        for (const value of [0, 1, max, max + 1, 1.5])
            compare(defaults, {version:1, [max > 256 ? 'limits' : 'continuations']:{[name]:value}}, value === 1 || value === max);
    }
    compare(defaults, {version:1, limits:{operationTimeout:'1ms'}, tools:{allow:[],deny:[]}}, true);
    for (const patch of [{ limits:{operationTimeout:'0s'} }, { backendSession:{maxDuration:'24:00:00'} },
        {backendSession:{storageTtl:null}}, {tools:{allow:['a','a']}}, {limits:{maxTotalResponseSize:'3MB'}}])
        compare(defaults, {version:1, ...patch}, false);
    const search = json(join(examples, backend));
    compare(backend, { ...search, continuations: { maxRounds: 33 } }, false);
    compare(backend, { ...search, continuations: { maxInputs: 256 } }, true);
    const oauth = json(join(examples, 'backends/issues.json')).auth;
    for (const auth of [
        { ...oauth, clientId: 'mixed' }, { ...oauth, headers: search.auth.headers },
        { ...oauth, registration: 'preRegistered' },
        { ...oauth, registration: 'clientMetadata', clientId: 'no-url' },
        { mode: 'relay', mappings: [] },
        { mode: 'headers', headers: [{ name: 'Authorization', value: 'public' }] },
        { mode: 'headers', headers: [{ name: 'X-Test', secretFile: 'search_token', value: 'public' }] }
    ]) compare(backend, { ...search, auth }, false, auth.mode);
    compare(backend, { ...search, auth: { ...oauth, registration: 'preRegistered', clientId: 'client', clientSecretFile: 'search_token' } }, true);
    compare(backend, { ...search, auth: { ...oauth, registration: 'clientMetadata', clientId: 'https://example.org/client' } }, true);
    const internal = json(join(examples, policy));
    const rule = internal;
    const application = { kind: 'workload', tenants: rule.tenants, anyRole: ['Read'] };
    for (const invalid of [
        { ...rule, tenants: [] }, { ...rule, audiences: [] }, { ...rule, requiredScopes: undefined },
        { ...application, requiredScopes: ['Read'] }, { ...application, anyRole: undefined }
    ]) compare(policy, invalid, false);
    compare(policy, application, true);
    const east = json(join(examples, portal));
    compare(portal, { ...east, origin: 'https://east.example.org/path' }, false);
    compare(portal, { ...east, hosts: [] }, true);
    compare(portal, { ...east, backends: [] }, true);
});


test('portal mappings share structural constraints and loader-only graph checks', t => {
    const { graph, compare, validate } = fixture(t);
    const file = 'portals/east.json';
    const portal = json(join(graph, file));
    const mapping = { name: 'issues' };
    compare(file, { ...portal, backends: [mapping, { ...mapping, connection:'work' }] }, true);
    for (const tools of [{}, { allow: [], deny: [] }, { allow: ['s*'], deny: ['search'] }])
        compare(file, { ...portal, backends: [{ name:'search' }, { ...mapping, tools }] }, true);
    for (const entry of ['issues', null, 1, {}, { name:null }, ...[
        { prefix: 'anything' }, {tools:{deny:null}}, {tools:{allow:null}}, {tools:{allow:[null]}},
        {tools:{allow:['a','a']}}, {tools:{deny:['bad name']}},
        { endpoint:'https://other.example.org' }, { auth:{} }, { allowAll:true }, { settings:{} },
        { connection:null }, { connection:'bad.id' }, { connection:'x'.repeat(65) }, { allowPrivate:true }, { unknown:false }
    ].map(fields => ({ ...mapping, ...fields }))])
        compare(file, { ...portal, backends:[entry] }, false, JSON.stringify(entry));
    for (const backends of [[{name:'none'}], [mapping, { ...mapping, connection:'default' }],
        [{ name:'search', connection:'default' }], [{ ...mapping, connection:'work' }, { ...mapping, connection:'work', tools:{} }]]) {
        const value = { ...portal, backends };
        checkSchema(file, value);
        writeFileSync(join(graph, file), JSON.stringify(value));
        validate(JSON.stringify(backends), false);
    }
    writeFileSync(join(graph, file), JSON.stringify({ ...portal, backends: [mapping] })
        .replace('"name":"issues"', '"name":"issues","name":"search"'));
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
        write(portal, { ...source(portal), backends:[{...first, connection:{mode:'selectable', ...choice}}] }, false);
        validate('invalid choice', false, local);
    }
    write(portal, { ...source(portal), backends:[{ ...first, choice:{} }] }, false);
    validate('fixed and selectable', false, local);
    for (const other of [{...second, connection:{...second.connection,id:first.connection.id}}]) {
        write(portal, { ...source(portal), backends:[first, other] });
        validate('duplicate ID or prefix', false, local);
    }
    write(portal, { ...source(portal), oauth:undefined,clients:undefined });
    validate('no interactive portal', false, local);
    write(portal, source(portal));
    const auth = { mode:'headers', headers:[{name:'X-Workspace', value:'public'}] };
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
        ['portals/east.json', { backends: [{ name: 'search', hooks }] }], [file, { settings: { hooks } }]])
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

test('host settings, environment and CLI select one graph and one secret mount', t => {
    const {graph, secrets} = fixture(t);
    const cwd = join(graph, '..');
    const write = (file, value) => writeFileSync(join(cwd, file), JSON.stringify(value));
    write('appsettings.json', {
        ConfigDirectory:'missing', SecretDirectory:'missing', TrustedProxies:['192.0.2.1'],
        OpenIddict:{ MinimumPruningAge:'2d' }, OTEL_SDK_DISABLED:true
    });
    write('appsettings.Fixture.json', {ConfigDirectory:graph, SecretDirectory:secrets, TrustedProxies:[]});
    const invoke = (valid, env = {}, ...args) => {
        const {status, stdout, stderr} = spawnSync('dotnet', [host, '--validate', ...args], {
            cwd, encoding:'utf8', env:{...process.env, DOTNET_ENVIRONMENT:'Fixture', ...env}
        });
        assert.equal(status, valid ? 0 : 1);
        assert(!(stderr + stdout).includes('seeded-') && !(stderr + stdout).includes(graph));
        return stdout;
    };
    const baseline = invoke(true);
    for (const path of ['src/Hosts/MCPGateway.Portal.Host', 'src/Hosts/MCPGateway.Portal.Host/bin/Release/net11.0'])
        assert(!Object.hasOwn(json(join(root, path, 'appsettings.json')), 'TrustedProxies'));
    write('appsettings.json', { OpenIddict:{ MinimumPruningAge:'2d' }, OTEL_SDK_DISABLED:true });
    write('appsettings.Fixture.json', {ConfigDirectory:graph, SecretDirectory:secrets});
    const omitted = invoke(true);
    assert.notEqual(baseline, omitted);
    const exact = invoke(true, {TrustedProxies__0:'192.0.2.1'});
    assert.notEqual(exact, baseline);
    assert.notEqual(exact, omitted);
    write('appsettings.json', { TrustedProxies:['192.0.2.1'], OpenIddict:{ MinimumPruningAge:'2d' } });
    assert.equal(exact, invoke(true));
    assert.equal(baseline, invoke(true, {TrustedProxies:'[]'}));
    assert.equal(exact, invoke(true, {TrustedProxies:'[]'}, '--TrustedProxies:0', '192.0.2.1'));
    const two = {TrustedProxies__0:'192.0.2.2', TrustedProxies__1:'192.0.2.3'};
    assert.equal(baseline, invoke(true, two, '--TrustedProxies=[]'));
    assert.equal(exact, invoke(true, two, '--TrustedProxies:0=192.0.2.1'));
    for (const invalid of [{TrustedProxies:''}, {TrustedProxies:'[ ]'}, {TrustedProxies:'[]', ...two},
        {TrustedProxies__00:'192.0.2.1'}, {TrustedProxies__0:'192.0.2.0/24'}, {TrustedProxies__0:'*'}])
        invoke(false, invalid, '--TrustedProxies=[]');
    for (const args of [['--TrustedProxies'], ['--TrustedProxies=[]', '--TrustedProxies:0=192.0.2.1'],
        ['--TrustedProxies:0=192.0.2.1', '--TrustedProxies:0=192.0.2.2'], ['--TrustedProxies:1=192.0.2.1']])
        invoke(false, {}, ...args);
    write('appsettings.Fixture.json', {ConfigDirectory:graph, SecretDirectory:secrets, TrustedProxies:[]});
    assert.equal(baseline, invoke(true));
    assert.equal(baseline, invoke(true, { OpenIddict__MinimumPruningAge:'48h' }));
    assert.notEqual(baseline, invoke(true, { OpenIddict__MinimumPruningAge:'1d' }));
    assert.notEqual(baseline, invoke(true, { TrustedProxies__0:'192.0.2.1' }));
    const overrides = {ConfigDirectory:'missing', SecretDirectory:'missing', OpenIddict__MinimumPruningAge:'3d'};
    invoke(false, overrides);
    assert.equal(baseline, invoke(true, overrides, '--ConfigDirectory', graph, '--SecretDirectory', secrets,
        '--OpenIddict:MinimumPruningAge=2d'));
    invoke(false, {TrustedProxies__1:'192.0.2.1'});
    invoke(false, {OpenIddict__MinimumPruningAge:'14'});
    write('appsettings.Fixture.json', {ConfigDirectory:graph, SecretDirectory:secrets});
    assert.notEqual(baseline, invoke(true));
    for (const patch of [{TrustedProxies:null}, {OpenIddict:{MinimumPruningAge:'0s'}}, {unknown:'seeded-private'}]) {
        write('appsettings.Fixture.json', { ConfigDirectory:graph, SecretDirectory:secrets, ...patch });
        invoke(false);
    }
});

test('typed references, secret sources, overrides and legacy fields fail closed', t => {
    const {graph, validate} = fixture(t);
    const shared = join(graph, 'shared');
    const check = (name, patch, valid = false) => {
        const file = join(shared, name + '.json');
        const original = json(file);
        writeFileSync(file, JSON.stringify({...original,...patch}));
        validate(name + ' ' + Object.keys(patch), valid, shared);
        writeFileSync(file, JSON.stringify(original));
    };
    check('policies/engineering', {clientIds:['$proxy']}, true);
    for (const patch of [{clientIds:['$corporate']}, {clientIds:['$unknown']}, {tenants:['$proxy']},
        {anyRole:['$proxy']}, {anyGroup:['$mcpgateway-api']}, {requiredScopes:['extra']}, {version:1}, {id:'engineering'}])
        check('policies/engineering', patch);
    check('identities', {groups:{corporate:'22222222-2222-4222-8222-222222222222'}});
    check('policies/automation', {clientIds:['$proxy']});
    check('auth/issues', {issuer:'https://login.microsoftonline.com/$corporate/v2.0',
        scopes:['api://$mcpgateway-api/.default']}, true);
    for (const patch of [{clientSecretEnv:'EXAMPLE_ENTRA_PROXY_SECRET'}, {clientSecretFile:undefined,clientSecretEnv:'MISSING_TEST_ENV'},
        {issuer:'https://login.microsoftonline.com/$mcpgateway-api/v2.0'}, {issuer:'https://$corporate.example.org'},
        {clientSecret:'seeded-plaintext'}, {clientSecretEnv:'invalid-var'}, {mode:'none'}, {registration:'dynamic'}])
        check('auth/issues', patch);
    check('backends/issues', {auth:{use:'issues', scopes:['read']}}, true);
    for (const patch of [{issuer:'https://issuer.example.org'}, {headers:[{name:'X-Extra',value:'x'}]},
        {clientId:'other'}, {registration:'dynamic'}, {scopes:[]}])
        check('backends/issues', {auth:{use:'issues', ...patch}});
    const proxy = json(join(shared, 'entra/corporate.json')).proxy;
    check('entra/corporate', {proxy:{...proxy, applicationIdUri:undefined}});
    check('entra/corporate', {apiAudiences:['$mcpgateway-api','$engineering-agent'],
        proxy:{...proxy, applicationIdUri:undefined}});
    check('defaults', {trustedProxies:[]});
    check('defaults', {openIddictRetention:'14d'});
    for (const value of ['1MB', '0B','-1KiB','2048MiB','999999999999999999999B'])
        check('defaults', {limits:{maxTotalResponseSize:value}});
    check('defaults', {limits:{operationTimeout:'50d'}});
    check('portals/engineering', {clients:{allowRegistration:true,registered:['codex']}});
    check('portals/engineering', {oauth:false,clients:undefined});
    mkdirSync(join(shared, 'hooks'));
    writeFileSync(join(shared, 'hooks/named.json'), '{}');
    validate('premature named hook', false, shared, /named hooks/);
});

test('assembled mappings reject derived collisions and auth profiles reject changes of trust', t => {
    const {graph, validate} = fixture(t);
    const east = json(join(graph, 'portals/east.json'));
    const search = json(join(graph, 'backends/search.json'));
    const issues = json(join(graph, 'backends/issues.json'));
    const put = (path, value) => writeFileSync(join(graph, path + '.json'), JSON.stringify(value));

    put('portals/east', {...east, backends:[{name:'search'}, {name:'issues', connection:'work'}]});
    put('backends/search', {...search, code:'work_issue'});
    validate('derived collision', false);
    put('backends/search', {...search, code:'WORK_issue'});
    validate('case-equivalent collision', false);
    put('backends/search', {...search, code:'work_issue_site'});
    validate('whole prefix with underscores', true);
    for (const connection of ['bad__name', 'bad_', 'w'.repeat(64)]) {
        put('backends/issues', {...issues, code:'i'.repeat(64)});
        put('portals/east', {...east, backends:[{name:'issues', connection}]});
        validate('reserved delimiters and combined maximum', false);
    }
    put('backends/issues', issues);
    put('portals/east', east);
    mkdirSync(join(graph, 'auth'));
    put('auth/common', search.auth);
    put('backends/search', {...search, auth:{use:'common'}});
    validate('equivalent profile use', true);
    for (const patch of [{headers:[{name:'x-WORKSPACE', value:'other'}]}, {scopes:['read']},
        {clientId:'other'}, {issuer:'https://login.example.org'}, {mode:'relay'}]) {
        put('backends/search', {...search, auth:{use:'common', ...patch}});
        validate('cannot override profile trust or fixed destination', false);
    }
    put('auth/common', {
        mode:'relay', mappings:[{from:'X-Backend-Token', to:'Authorization',prefix:'Bearer ',required:true}]
    });
    put('backends/search', {...search, auth:{use:'common',headers:[{name:'X-Workspace', value:'public'}]}});
    validate('relay with independent fixed destination', true);
    put('backends/search', {...search,auth:{use:'common',headers:[{name:'authorization',secretFile:'search_token'}]}});
    validate('fixed header collides with relay destination', false);
    put('backends/search', search);
    put('auth/common', {use:'common'});
    validate('unused recursive profile', false);
});
