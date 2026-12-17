"""Run with Python; exercises Windows npm launch paths without requiring Blender."""
import importlib.util
from pathlib import Path
from types import SimpleNamespace
import tempfile
import unittest
from unittest.mock import patch

module = Path(__file__).resolve().parents[1] / 'vecxy_usd/cli.py'
spec = importlib.util.spec_from_file_location('vecxy_preview_cli', module)
cli = importlib.util.module_from_spec(spec)
spec.loader.exec_module(cli)


class PreviewCliTests(unittest.TestCase):
    def test_windows_npm_wrapper_uses_node_and_raw_argv(self):
        with tempfile.TemporaryDirectory(prefix='vecxy preview & ') as directory:
            root = Path(directory)
            npm = root / 'User Profile/AppData/Roaming/npm'
            script = npm / 'node_modules/vecxy/bin/vecxy.js'
            script.parent.mkdir(parents=True)
            script.write_text('// fixture')
            wrapper = npm / 'vecxy.cmd'
            wrapper.write_text('@fixture')
            node = root / 'Program Files/nodejs/node.exe'
            node.parent.mkdir(parents=True)
            node.write_text('fixture')
            environment = {'APPDATA': str(root / 'User Profile/AppData/Roaming')}
            with patch.object(cli, 'os', SimpleNamespace(name='nt', environ=environment)), \
                 patch.object(cli.shutil, 'which', side_effect=lambda name: str(node) if name == 'node' else None):
                self.assertEqual(cli.command(), [str(node), str(script)])
                self.assertNotIn('cmd.exe', cli.command())

    def test_missing_cli_has_a_clear_error(self):
        with tempfile.TemporaryDirectory() as directory:
            with patch.object(cli.shutil, 'which', return_value=None), \
                 patch.object(cli.Path, 'home', return_value=Path(directory)), \
                 patch.object(cli, 'os', SimpleNamespace(name='posix', environ={})):
                with self.assertRaisesRegex(ValueError, 'Install the vecxy npm CLI'):
                    cli.command()


if __name__ == '__main__':
    unittest.main()
