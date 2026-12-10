import json
import os
import runpy
import socket
import sys
import time
from pathlib import Path


def canonical(path):
    return os.path.normcase(os.path.realpath(path))


def main(module_path, request_path):
    source = runpy.run_path(module_path)
    request_path = Path(request_path)
    request = json.loads(request_path.read_text(encoding='utf-8'))
    editor_script = request_path.with_name('live_editor.py')
    config = source['RemoteExecutionConfig']()
    with socket.socket() as probe:
        probe.bind(('127.0.0.1', 0))
        config.command_endpoint = probe.getsockname()
    connection = source['RemoteExecution'](config)
    dispatched = False
    try:
        connection.start()
        time.sleep(2.2)
        project_root = canonical(os.path.dirname(request['project']))
        engine = canonical(request['engine'])
        matches = [node for node in connection.remote_nodes
                   if node.get('project_root') and canonical(node['project_root']) == project_root
                   and node.get('engine_root') and canonical(node['engine_root']) == engine]
        if len(matches) != 1:
            raise RuntimeError('Expected one local editor for the bound project and UE install. '
                               f'Found {len(matches)}. Open the project and enable Python Remote Execution.')
        connection.open_command_connection(matches[0]['node_id'])
        script = ascii(str(editor_script))
        command = (f"exec(compile(open({script}, 'rb').read(), {script}, 'exec'), "
                   f"{{'request_file': {ascii(str(request_path))}}})")
        if request['operation'] == 'python':
            print('PIX_READY', flush=True)
            if sys.stdin.readline().strip() != 'GO':
                raise RuntimeError('PIX did not authorize dispatch for this run.')
        dispatched = True
        connection.run_command(command, raise_on_failure=True)
        return 0
    except Exception as error:
        print(str(error), file=sys.stderr)
        return 3 if dispatched else 2
    finally:
        connection.stop()


if __name__ == '__main__':
    sys.exit(main(*sys.argv[1:]))
