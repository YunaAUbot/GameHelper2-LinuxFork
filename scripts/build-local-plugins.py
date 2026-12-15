#!/usr/bin/env python3
"""Build the managed fork and canonical plugins, then deploy without replacing user state."""
import argparse
import contextlib
import fcntl
import hashlib
import importlib.util
import itertools
import json
import os
from pathlib import Path
import re
import shlex
import shutil
import stat
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET


MANIFEST = 'local-build-manifest.json'


class BuildError(Exception):
    pass


def load_helper(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def run(command, cwd, capture=False):
    try:
        result = subprocess.run(command, cwd=cwd, check=True, text=True,
                                stdout=subprocess.PIPE if capture else None)
    except subprocess.CalledProcessError as error:
        if capture and error.stdout:
            print(error.stdout, file=sys.stderr)
        raise BuildError(f'Command failed ({error.returncode}): {" ".join(map(str, command))}') from error
    return result.stdout.strip() if capture else None


def write_references(path, references):
    root = ET.Element('Project')
    group = ET.SubElement(root, 'ItemGroup')
    ET.SubElement(group, 'ProjectReference',
                  Remove="@(ProjectReference->WithMetadataValue('Filename', 'GameHelper'))")
    for dll in references:
        reference = ET.SubElement(group, 'Reference', Include=dll.stem)
        ET.SubElement(reference, 'HintPath').text = str(dll)
        ET.SubElement(reference, 'Private').text = 'false'
    # Imported after project declarations: local builds must never deploy into host output.
    for name in ('CopyFiles', 'CopyTextures'):
        ET.SubElement(root, 'Target', Name=name, Condition="'$(LocalPluginBuild)' != 'true'")
    ET.indent(root)
    ET.ElementTree(root).write(path, encoding='utf-8', xml_declaration=True)


def assembly_name(dotnet, project, properties):
    raw = run([dotnet, 'msbuild', str(project), '-nologo', '-p:Configuration=Release',
               *properties, '-getProperty:AssemblyName,IsTestProject'], project.parent, capture=True)
    try:
        evaluated = json.loads(raw)['Properties']
        name = evaluated['AssemblyName']
    except (ValueError, KeyError, TypeError) as error:
        raise BuildError(f'Cannot evaluate AssemblyName for {project}: {raw}') from error
    if str(evaluated.get('IsTestProject', '')).lower() == 'true':
        raise BuildError(f'Test project unexpectedly discovered as a plugin: {project}')
    if not isinstance(name, str) or not re.fullmatch(r'[A-Za-z][A-Za-z0-9_.-]{0,79}', name):
        raise BuildError(f'Unsupported plugin assembly name {name!r}: {project}')
    return name


def personal_state(relative, worker):
    if worker.is_configuration(relative) or worker.metadata(relative):
        return True
    if any(part.lower() in ('config', 'configs', 'cache', 'caches', 'history',
                            'diagnostics', 'ipc', 'backups')
           or part.lower().startswith('.git') for part in relative.parts):
        return True
    return (relative.suffix.lower() in ('.json', '.ini', '.cfg', '.toml', '.yaml', '.yml',
                                        '.xml', '.txt', '.log', '.csv', '.db', '.sqlite')
            and re.search(r'(^|[._-])(cache|history|settings|preferences|options|state)([._-]|$)',
                          relative.name, re.I) is not None)


def configuration_default(relative, worker):
    return worker.is_configuration(relative) or relative.as_posix().lower() == 'settings.txt'


def output_files(output, worker):
    files = []
    for directory, dirs, names in os.walk(output, followlinks=False):
        for name in dirs + names:
            if (Path(directory) / name).is_symlink():
                raise BuildError(f'Build output contains a symlink: {Path(directory) / name}')
        for name in sorted(names):
            source = Path(directory) / name
            relative = source.relative_to(output)
            if not personal_state(relative, worker) or configuration_default(relative, worker):
                files.append((source, relative))
    return sorted(files)


def check_destination(path, root):
    for entry in (path, *path.parents):
        if entry.is_symlink():
            raise BuildError(f'Deployment destination contains a symlink: {entry}')
        if entry == root:
            break
    if path.exists() and not path.is_file():
        raise BuildError(f'Deployment file conflicts with an existing directory: {path}')
    for parent in path.parents:
        if parent == root:
            break
        if parent.exists() and not parent.is_dir():
            raise BuildError(f'Deployment directory conflicts with an existing file: {parent}')


@contextlib.contextmanager
def launcher_lock():
    # Start-GameHelper2.sh already holds this lock on descriptor 9. Duplicating
    # the same open file description keeps its lock alive without unlocking it.
    directory = Path(os.environ.get('XDG_RUNTIME_DIR') or '/tmp')
    path = Path(os.environ.get('GH2_LOCK_FILE') or directory / f'gamehelper2-poe2-{os.getuid()}.lock')
    try:
        inherited = os.get_inheritable(9) and os.path.samestat(os.fstat(9), path.stat())
    except (OSError, ValueError):
        inherited = False
    fd = os.dup(9) if inherited else os.open(path, os.O_CREAT | os.O_WRONLY | os.O_NOFOLLOW, 0o600)
    try:
        try:
            fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError as error:
            raise BuildError('GameHelper2 is running or a deployment is already in progress.') from error
        yield
    finally:
        os.close(fd)


def source_revision(root):
    if not (root / '.git').exists():
        return None
    return run(['git', 'rev-parse', '--verify', 'HEAD'], root, capture=True)


def source_digest(paths, worker):
    """Include uncommitted inputs; neither a Git SHA alone nor obj/bin is a build identity."""
    digest = hashlib.sha256()

    def add(path, relative):
        digest.update(os.fsencode(relative))
        digest.update(b'\0')
        digest.update(bytes.fromhex(worker.sha256(path)))

    for root in paths:
        if root.is_file():
            add(root, root.name)
            continue
        if not root.is_dir():
            raise BuildError(f'Source directory missing: {root}')
        for base, dirs, names in os.walk(root):
            dirs[:] = sorted(d for d in dirs if d not in ('.git', 'obj', 'bin', '__pycache__', '.git-source'))
            for name in sorted(names):
                if name == '.git':
                    continue
                path = Path(base) / name
                add(path, path.relative_to(root.parent))
    return digest.hexdigest()


def sources(repo, scripts, projects, worker):
    revision = source_revision(repo)
    inputs = [repo / name for name in ('GameHelper', 'GameOffsets', 'renderer-src',
                                       'run-gamehelper2-linux.sh', 'Plugins/Directory.Build.targets',
                                       'Directory.Build.props', 'NuGet.config')]
    inputs.append(scripts)
    output = {'GameHelper': dict(commit=revision, sha256=source_digest(inputs, worker))}
    for name, project in projects:
        output[name] = dict(commit=source_revision(project.parent) or revision,
                            sha256=source_digest([project.parent], worker))
    return output


def inventory(runtime):
    # The lock covers the host and updater, not manual changes during staging.
    entries = {}
    for path in itertools.chain((runtime,), runtime.rglob('*')):
        info = path.lstat()
        if not (stat.S_ISDIR(info.st_mode) or stat.S_ISREG(info.st_mode)):
            raise BuildError(f'Cannot stage a symlink or special file: {path}')
        entries[path.relative_to(runtime)] = (info.st_dev, info.st_ino, info.st_size,
                                              info.st_mtime_ns, info.st_ctime_ns)
    return entries


def verify_files(root, files, worker):
    for relative, expected in files.items():
        path = root / relative
        if not path.is_file() or worker.sha256(path) != expected:
            raise BuildError(f'Build output changed during deployment: {relative}')


def deploy(runtime, deployment, manifest, worker):
    """Publish a complete sibling tree in one renameat2, never a partial file set."""
    before = inventory(runtime)
    for state in runtime.glob('Plugins/*/' + worker.STATE):
        if json.loads(state.read_text()).get('pending'):
            raise BuildError('Activate pending Git updates before replacing plugin folders.')
    replacements = {destination.relative_to(runtime): source for source, destination in deployment}
    if Path(MANIFEST) in replacements:
        raise BuildError(f'Build output conflicts with reserved {MANIFEST}.')
    for relative in replacements:
        local = Path(*relative.parts[2:]) if relative.parts[0] == 'Plugins' else relative
        if relative in before and configuration_default(local, worker):
            raise BuildError(f'Configuration appeared during the build; retained {relative}.')
    executable = {Path('gamehelper2-gpu-overlay'), Path('run-gamehelper2-linux.sh')}
    backup = Path(tempfile.mkdtemp(prefix=f'.{runtime.name}-backup-', dir=runtime.parent))
    candidate = backup / runtime.name

    def replaced(directory, names):
        base = Path(directory).relative_to(runtime)
        return [name for name in names if base / name in replacements or base / name == Path(MANIFEST)]

    try:
        # Keep independent state copies: hard links would let a later run modify the backup.
        shutil.copytree(runtime, candidate, ignore=replaced, symlinks=True)
        for relative, source in replacements.items():
            current = runtime / relative
            target = candidate / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, target)
            if current.exists():
                shutil.copymode(current, target)
            if relative in executable and not os.access(target, os.X_OK):
                target.chmod(target.stat().st_mode | 0o111)
        worker.atomic(candidate / MANIFEST, manifest)
        worker.safe_tree(candidate)
        verify_files(candidate, manifest['files'], worker)
        if inventory(runtime) != before:
            raise BuildError('Runtime changed during staging; no files replaced.')
    except BaseException:
        shutil.rmtree(backup)
        raise

    # Once the exchange begins never clean up this path: even interruption
    # immediately after the syscall leaves one complete tree in each location.
    try:
        worker.exchange(candidate, runtime)
    except worker.InstallError as error:
        raise BuildError(f'Atomic deployment failed; runtime retained. Staged tree: {candidate}') from error
    try:
        verify_files(runtime, manifest['files'], worker)
        if json.loads((runtime / MANIFEST).read_text()) != manifest:
            raise BuildError('Published manifest does not describe this build.')
    except BaseException:
        try:
            worker.exchange(candidate, runtime)
        except (worker.InstallError, OSError) as error:
            raise BuildError(f'Rollback failed. Previous runtime retained at {candidate}') from error
        raise
    return candidate


def main():
    scripts = Path(__file__).resolve().parent
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--repo', type=Path, default=scripts.parent,
                        help='Host repository containing canonical Plugins sources')
    parser.add_argument('--runtime', type=Path,
                        help='Installed runtime (default: REPO/dist/GameHelper2-linux)')
    parser.add_argument('--build-only', action='store_true',
                        help='Build and validate every plugin without deploying files')
    args = parser.parse_args()
    repo = args.repo.resolve()
    runtime = (args.runtime or repo / 'dist' / 'GameHelper2-linux').resolve()
    if not (repo / 'Plugins').is_dir():
        raise BuildError(f'Plugin source directory is missing: {repo / "Plugins"}')
    if not (runtime / 'GameHelper.dll').is_file():
        raise BuildError(f'Installed GameHelper.dll is missing: {runtime}')
    plugins = runtime / 'Plugins'
    if plugins.resolve() == (repo / 'Plugins').resolve():
        raise BuildError('Runtime Plugins must not point at canonical source Plugins.')
    discovery = load_helper('local_plugin_discovery', scripts / 'discover-linux-plugins.py')
    worker = load_helper('local_plugin_worker', scripts / 'git-plugin-worker.py')
    projects = discovery.discover(repo)
    if not projects:
        raise BuildError(f'No production plugin projects found in {repo / "Plugins"}')
    try:
        with contextlib.nullcontext() if args.build_only else launcher_lock():
            build(repo, runtime, plugins, scripts, projects, worker, args.build_only)
    except worker.InstallError as error:
        raise BuildError(str(error)) from error


def build(repo, runtime, plugins, scripts, projects, worker, build_only):
    source_ids = sources(repo, scripts, projects, worker)
    dotnet = os.environ.get('DOTNET', 'dotnet')
    with tempfile.TemporaryDirectory(prefix='gamehelper-local-plugins-') as directory:
        temporary = Path(directory)
        host = temporary / 'host'
        print('Building the managed GameHelper host for local plugins.', flush=True)
        run([dotnet, 'publish', str(repo / 'GameHelper/GameHelper.csproj'),
             '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true',
             '-p:EnableWindowsTargeting=true', '-p:SkipNativeGpuOverlayBuild=true',
             '-p:GenerateDocumentationFile=false', '-o', str(host)], repo)
        print('Building the native overlay companion for the same host.', flush=True)
        native_flags = shlex.split(run(['pkg-config', '--cflags', '--libs',
                                       'x11', 'xext', 'xrender', 'gl'], repo, capture=True))
        run(['cc', '-Wall', '-Wextra', '-Werror', '-O2',
             str(repo / 'renderer-src/gamehelper2-gpu-overlay.c'), *native_flags,
             '-lm', '-o', str(host / 'gamehelper2-gpu-overlay')], repo)
        shutil.copyfile(repo / 'run-gamehelper2-linux.sh', host / 'run-gamehelper2-linux.sh')
        (host / 'scripts').mkdir(exist_ok=True)
        shutil.copyfile(scripts / 'git-plugin-worker.py', host / 'scripts' / 'git-plugin-worker.py')
        checker_source = Path('scripts/plugin-assembly-check')
        (host / checker_source).mkdir()
        for filename in ('PluginAssemblyCheck.csproj', 'Program.cs'):
            shutil.copyfile(scripts / checker_source.name / filename, host / checker_source / filename)
        try:
            references = worker.host_references(host)
        except (worker.InstallError, KeyError, TypeError) as error:
            raise BuildError(f'Cannot read built host dependencies: {error}') from error
        if not any(dll.name == 'GameHelper.dll' for dll in references):
            raise BuildError('Built dependency manifest does not provide GameHelper.dll.')
        host_names = {dll.name.casefold() for base in (runtime, host) for dll in base.glob('*.dll')}
        reference_targets = temporary / 'installed-host.targets'
        write_references(reference_targets, references)
        properties = ['-p:EnableWindowsTargeting=true', f'-p:GameHelperHostRoot={repo}',
                      f'-p:GameHelperRuntimeRoot={host}', '-p:LocalPluginBuild=true',
                      f'-p:LocalPluginReferenceTargets={reference_targets}',
                      '-p:SkipNativeGpuOverlayBuild=true', '-p:CopyLocalLockFileAssemblies=true']
        properties.append('-p:GenerateDocumentationFile=false')
        names = set()
        builds = []
        existing = {entry.name.casefold(): entry.name for entry in plugins.iterdir()} if plugins.is_dir() else {}
        for _, project in projects:
            name = assembly_name(dotnet, project, properties)
            if name.casefold() in names:
                raise BuildError(f'Duplicate plugin assembly name: {name}')
            if (name + '.dll').casefold() in host_names:
                raise BuildError(f'Plugin assembly conflicts with an installed host assembly: {name}')
            if name.casefold() in existing and existing[name.casefold()] != name:
                raise BuildError(f'Runtime plugin folder differs only by case: {name}')
            names.add(name.casefold())
            builds.append((name, project, temporary / 'plugins' / name))

        validator = temporary / 'validator'
        run([dotnet, 'build', str(scripts / 'plugin-assembly-check' / 'PluginAssemblyCheck.csproj'),
             '-c', 'Release', '-p:LocalPluginBuild=true', '-o', str(validator)], repo)
        checker = validator / 'PluginAssemblyCheck.dll'
        if not checker.is_file():
            raise BuildError(f'Assembly validator build produced no runnable assembly: {checker}')

        assemblies = []
        for dll in references:
            if dll.stem in ('GameHelper', 'GameOffsets', 'ClickableTransparentOverlay'):
                assemblies.append(json.loads(run([dotnet, str(checker), str(dll), '--host'], repo, capture=True)))

        deployment = []
        for source, relative in output_files(host, worker):
            if relative.parts[0].lower() == 'plugins':
                raise BuildError(f'Host publish unexpectedly contains plugin files: {relative}')
            destination = runtime / relative
            if configuration_default(relative, worker) and destination.exists():
                continue
            if not build_only:
                check_destination(destination, runtime)
            deployment.append((source, destination))
        for name, project, output in builds:
            print(f'Building local plugin {name}: {project}', flush=True)
            run([dotnet, 'build', str(project), '-c', 'Release', *properties, '-o', str(output)],
                project.parent)
            dll = output / (name + '.dll')
            if not dll.is_file():
                raise BuildError(f'Build produced no plugin assembly: {dll}')
            with dll.open('rb') as assembly:
                if assembly.read(2) != b'MZ':
                    raise BuildError(f'Build produced an invalid plugin assembly: {dll}')
            assemblies.append(json.loads(run([dotnet, str(checker), str(dll), str(host)], repo, capture=True)))
            files = output_files(output, worker)
            # Host dependencies must resolve from the installed application, not plugins.
            for source, _ in files:
                if source.suffix.lower() == '.dll' and source.name.casefold() in host_names:
                    source.unlink()
            for source, relative in files:
                if not source.exists():
                    continue
                destination = plugins / name / relative
                # Declared configuration assets supply missing defaults only.
                if configuration_default(relative, worker) and destination.exists():
                    continue
                if not build_only:
                    check_destination(destination, runtime)
                deployment.append((source, destination))

        # A local update changes the host for existing Git/manual plugins too.
        if plugins.is_dir():
            for folder in sorted(plugins.iterdir()):
                dll = folder / (folder.name + '.dll')
                if folder.name.casefold() not in names and dll.is_file():
                    run([dotnet, str(checker), str(dll), str(host)], repo, capture=True)
        if source_ids != sources(repo, scripts, projects, worker):
            raise BuildError('Sources changed during the build; rebuild before deploying.')
        hashes = {str(destination.relative_to(runtime)): worker.sha256(source)
                  for source, destination in deployment}
        manifest = dict(schema=1, sources=source_ids, assemblies=assemblies, files=hashes,
                        checks=dict(hostPublish='passed', nativeCompile='passed',
                                    pluginBuild='passed', pluginEntryPoints='passed',
                                    hostReferences='passed'))
        if build_only:
            output = repo / 'artifacts' / MANIFEST
            output.parent.mkdir(exist_ok=True)
            worker.atomic(output, manifest)
            print(f'Validated {len(builds)} local plugins; no runtime files changed. Manifest: {output}')
            return
        check_destination(runtime / MANIFEST, runtime)
        backup = deploy(runtime, deployment, manifest, worker)
        print(f'Deployed the managed host and {len(builds)} validated local plugins to {runtime}.')
        print(f'Previous installation retained at {backup}.')


if __name__ == '__main__':
    try:
        main()
    except (BuildError, OSError, ValueError, ET.ParseError) as error:
        print(f'Local plugin build/deploy failed: {error}', file=sys.stderr)
        sys.exit(1)
