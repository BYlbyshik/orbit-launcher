"""Use the disposable Orbit308QA profile created by transport_android_groups.
No live Telegram, system proxy changes or VPN. Only test addresses are stored.
"""
import argparse
from pathlib import Path
import time

from transport_android import Mobile


def check(phone):
    def restart():
        phone.run('shell', 'am', 'force-stop', phone.package)
        phone.run('shell', 'am', 'start', '-n', phone.package + '/.MainActivity')
        time.sleep(2)
        if any('Вернуться к пульту' in phone.names(x) for x in phone.ui()):
            phone.tap('Вернуться к пульту')
        phone.locate('OrbitFixture')
        phone.locate('.*VPN выключен.*')

    def proxy():
        phone.tap('Сети')
        phone.locate('OrbitFixture')
        phone.tap('Координация')
        phone.tap('Прокси')

    restart()
    proxy()
    phone.tap('SOCKS5')
    phone.tap('127.0.0.1:1080')
    phone.run('shell', 'input', 'text', '127.0.0.1:19080')
    phone.tap('Сохранить')
    phone.locate('Прокси.*SOCKS5')
    time.sleep(1)
    restart()
    proxy()
    phone.locate('127.0.0.1:19080')
    phone.tap('Система')
    phone.tap('Сохранить')
    phone.locate('Прокси.*Система')
    print('Restored the network and encrypted SOCKS5 settings on Android with VPN off.', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--adb', required=True, type=Path)
    parser.add_argument('--port', required=True, type=int)
    parser.add_argument('--serial', required=True)
    args = parser.parse_args()
    check(Mobile(args.adb, args.port, args.serial, True, '3.0.10-preview.1'))
