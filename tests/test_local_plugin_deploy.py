"""Exercise the local installer in a disposable runtime on the same filesystem."""
import importlib.util
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest import mock

SCRIPTS = Path(__file__).resolve().parents[1] / 'scripts'
spec = importlib.util.spec_from_file_location('builder', SCRIPTS / 'build-local-plugins.py')
builder = importlib.util.module_from_spec(spec)
spec.loader.exec_module(builder)
worker = builder.load_helper('worker', SCRIPTS / 'git-plugin-worker.py')


class LocalDeploy(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.runtime = self.root / 'runtime'
        self.plugin = self.runtime / 'Plugins/Fixture'
        self.plugin.mkdir(parents=True)
        self.settings = self.plugin / 'settings.json'
        self.settings.write_text('private')
        self.deployment = []
        self.manifest = {'files': {}}
        for relative in ('GameHelper.dll', 'Plugins/Fixture/Fixture.dll', 'run-gamehelper2-linux.sh'):
            target = self.runtime / relative
            target.write_text('previous')
            source = self.root / target.name
            source.write_text('current')
            self.deployment.append((source, target))
            self.manifest['files'][relative] = worker.sha256(source)
        self.previous = worker.file_hashes(self.runtime)

    def deploy(self):
        return builder.deploy(self.runtime, self.deployment, self.manifest, worker)

    def test_backup_is_independent_and_keeps_settings(self):
        backup = self.deploy()
        self.assertEqual('current', (self.plugin / 'Fixture.dll').read_text())
        self.assertEqual(self.manifest, json.loads((self.runtime / builder.MANIFEST).read_text()))
        self.assertTrue(os.access(self.runtime / 'run-gamehelper2-linux.sh', os.X_OK))
        self.assertEqual('private', self.settings.read_text())
        self.settings.write_text('changed')
        self.assertEqual(self.previous, worker.file_hashes(backup))

    def test_invalid_staged_build_never_replaces_files(self):
        (self.root / 'Fixture.dll').write_text('changed after validation')
        with self.assertRaises(builder.BuildError):
            self.deploy()
        self.assertEqual(self.previous, worker.file_hashes(self.runtime))

    def test_rollback_after_atomic_publication(self):
        exchange = worker.exchange

        def corrupt_new_build(left, right):
            exchange(left, right)
            if (right / builder.MANIFEST).exists():
                (right / 'GameHelper.dll').write_text('invalid')

        with mock.patch.object(worker, 'exchange', side_effect=corrupt_new_build):
            with self.assertRaises(builder.BuildError):
                self.deploy()
        self.assertEqual(self.previous, worker.file_hashes(self.runtime))

    def test_pending_installation_cannot_lose_folder_identity(self):
        key = self.plugin.stat().st_ino
        worker.atomic(self.plugin / worker.STATE, {'pending': {'token': 'a' * 32}})
        with self.assertRaises(builder.BuildError):
            self.deploy()
        self.assertEqual(key, self.plugin.stat().st_ino)

    def test_conflicting_launcher_refuses_deployment(self):
        with mock.patch.dict(os.environ, GH2_LOCK_FILE=str(self.root / 'launcher.lock')):
            with builder.launcher_lock():
                with self.assertRaises(builder.BuildError), builder.launcher_lock():
                    self.deploy()
        self.assertEqual(self.previous, worker.file_hashes(self.runtime))

    def test_source_digest_tracks_edits_not_compiler_outputs(self):
        first = builder.source_digest([self.plugin], worker)
        (self.plugin / 'obj').mkdir()
        (self.plugin / 'obj/Generated.cs').write_text('generated')
        self.assertEqual(first, builder.source_digest([self.plugin], worker))
        (self.plugin / 'Plugin.cs').write_text('new source')
        self.assertNotEqual(first, builder.source_digest([self.plugin], worker))


if __name__ == '__main__':
    unittest.main()
