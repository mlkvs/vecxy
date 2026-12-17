"""Pure-Python regression checks for the live log reader and phase detection."""
import importlib.util
from pathlib import Path
import tempfile
import unittest

module = Path(__file__).resolve().parents[1] / 'vecxy_usd/preview_log.py'
spec = importlib.util.spec_from_file_location('preview_log', module)
log = importlib.util.module_from_spec(spec)
spec.loader.exec_module(log)


class PreviewLogTests(unittest.TestCase):
    def test_tail_handles_utf8_split_across_reads_and_truncation(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'log with spaces.txt'
            reader = log.LogReader(path)
            self.assertEqual(reader.read(), '')
            text = 'Ошибка: персонаж'
            data = text.encode('utf-8')
            path.write_bytes(data[:1])
            self.assertEqual(reader.read(), '')
            with path.open('ab') as stream:
                stream.write(data[1:] + b'\r\n')
            self.assertEqual(reader.read(), text + '\n')
            self.assertEqual(reader.read(), '')
            path.write_bytes(b'new\n')
            self.assertEqual(reader.read(), 'new\n')

    def test_diagnostics_and_real_cli_stages(self):
        stage = 'Preparing preview'
        for line, expected in [
            ('Preparing Vecxy CLI...', 'Preparing CLI'),
            ('Preparing game assets...', 'Preparing assets'),
            ('Packaging game assets...', 'Packaging assets'),
            ('Restoring and building game...', 'Building game'),
            ('Game process: Game, PID 123', 'Starting game'),
            ('[15:00:00] [INFO] [OnInitialize] Assets directory', 'Game running')]:
            stage = log.stage_from_output(line, stage)
            self.assertEqual(stage, expected)
        self.assertEqual(log.stage_from_output('Warning: check skin weights', stage), stage)
        self.assertEqual(log.stage_from_output('System.InvalidOperationException: failure', stage), stage)

    def test_ansi_colors_do_not_pollute_log(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / 'launch.log'
            path.write_bytes(b'\x1b[31merror\x1b[0m\rnext\n')
            self.assertEqual(log.LogReader(path).read(), 'error\nnext\n')


if __name__ == '__main__':
    unittest.main()
