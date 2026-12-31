"""Android 14 disposable preview and a temporary Windows peer. No VPN or STUN.
Test only on the dedicated empty AVD with its private ADB server. Invitations
and comparison values stay in these test processes and the virtual clipboard.
"""
import argparse
from pathlib import Path
import json
import tempfile
import re
import time

from transport_android import Mobile
from transport_mesh import Node


def click(phone, text):
    for _ in range(4):
        for item in phone.ui():
            if text in phone.names(item) and item['enabled']=='true' and item['clickable']=='true':
                phone.tap(item)
                return
        phone.run('shell','input','swipe','331','890','332','433','290')
    raise AssertionError('Missing action '+text)


def fields(phone):
    return [v for v in phone.ui() if v['class'].endswith('EditText') and v['enabled']=='true']


def keyboard(phone, value):
    if not re.fullmatch(r'[A-Za-z0-9._-]+',value):
        raise ValueError('Unexpected fixture text')
    phone.run('shell','-T',data=("input text '" + value + "'\n").encode())
    time.sleep(.28)
    if 'mInputShown=true' in phone.run('shell','dumpsys','input_method'):
        phone.run('shell','input','keyevent','4')
        time.sleep(.35)


def until(node, condition, seconds=30):
    end=time.monotonic()+seconds
    while time.monotonic()<end:
        node.request()
        if condition():
            return
        time.sleep(.25)
    raise TimeoutError('Network stage '+node.pending.get('Stage','empty'))


def run(phone, binary):
    phone.run('shell','am','force-stop',phone.package)
    phone.run('shell','am','start','-n',phone.package+'/.MainActivity')
    phone.tap('Сети')
    options=phone.ui()
    if any('Создать сеть' in phone.names(n) for n in options):
        click(phone,'Создать сеть')
        edits=fields(phone)
        assert len(edits)==2
        for field,value in zip(edits, ('OrbitFixture','Mobile')):
            phone.tap(field)
            keyboard(phone,value)
        click(phone,'Создать сеть')
    phone.locate('OrbitFixture')
    phone.locate('VPN выключен.*')
    print('Local Android group profile loaded. VPN is off.',flush=True)
    click(phone,'Пригласить')
    click(phone,'Получить код')
    try:
        phone.locate('Копировать код')
        click(phone,'Копировать код')
        edit=fields(phone)
        if len(edit)!=1:
            raise RuntimeError('Expected a single answer field')
        phone.tap(edit[0])
        phone.run('shell','input','keyevent','279')
        time.sleep(.4)
        offer=fields(phone)[0]['text']
        if not re.fullmatch(r'OG3\.[A-Za-z0-9_-]+',offer):
            raise RuntimeError('Unexpected test offer')
        phone.run('shell','input','keycombination','113','29')
        phone.run('shell','input','keyevent','67')
        with tempfile.TemporaryDirectory() as root:
            node=Node(binary,Path(root),'Desktop').boot()
            try:
                node.request('answer',code=offer)
                until(node,lambda:node.pending.get('Code','').startswith('GA3.'))
                print('Windows accepted the Android invitation.',flush=True)
                keyboard(phone,node.pending['Code'])
                click(phone,'Соединиться')
                until(node,lambda:node.pending.get('Stage')=='verify' and node.pending.get('Verify'))
                value=node.pending['Verify']
                if not any(value in phone.names(n) for n in phone.ui()):
                    raise AssertionError('Verification mismatch')
                print('Matching verification on Windows and Android.',flush=True)
                node.request('confirm',peer=node.pending['Peer'],ticket=node.pending['Ticket'],session=node.pending['Session'])
                click(phone,'Код совпадает')
                until(node,lambda:node.pending.get('Stage')=='allow')
                node.request('allow',peer=node.pending['Peer'],ticket=node.pending['Ticket'],session=node.pending['Session'])
                click(phone,'Orbit Network')
                until(node,lambda:any(m['Linked'] for m in node.view.get('Members') or []))
                phone.locate('VPN выключен.*')
                phone.reveal('.*Orbit Network.*')
                print('Android and Windows linked in chat-only mode.',flush=True)
                phone.tap("Чаты")
                phone.locate(".*В сети.*OrbitFixture.*")
                phone.tap(".*В сети.*OrbitFixture.*")
                phone.locate('Сообщение')
                phone.tap(fields(phone)[0])
                keyboard(phone,'FromMobile')
                click(phone,'Отправить')
                until(node,lambda:any(m['Text']=='FromMobile' for m in node.view.get('Messages') or []))
                member=next(m for m in node.view['Members'] if m['Linked'])
                node.request('text',peer=member['ID'],ticket=member['Ticket'],
                             code=json.dumps(dict(ID='d8'*16, Text='FromDesktop')))
                phone.locate('FromDesktop')
                assert not node.view['Active']
                print('Two-way group messages delivered with VPN off.',flush=True)
                until(node, lambda:any(m.get("MediaReady") for m in node.view.get("Members") or []))
                # Start a call from the native thread. The fixture never accepts,
                # so no microphone or camera is opened on either endpoint.
                phone.locate("Записать голосовое сообщение")
                phone.tap("Позвонить")
                until(node, lambda:any(m.get("IncomingCall") for m in node.view.get("Members") or []))
                phone.tap("Отменить")
                until(node, lambda:not any(m.get("IncomingCall") for m in node.view.get("Members") or []))
                phone.locate("FromDesktop")
                phone.locate("Записать голосовое сообщение")
                print("Call rang and was cancelled without leaving the native thread.",flush=True)
            finally:
                node.close()
    finally:
        if any('Отменить' in phone.names(n) for n in phone.ui()):
            click(phone,'Отменить')


if __name__=='__main__':
    args=argparse.ArgumentParser()
    args.add_argument('binary',type=Path)
    args.add_argument('--adb',required=True,type=Path)
    args.add_argument('--port',required=True,type=int)
    args.add_argument('--serial',required=True)
    opts=args.parse_args()
    run(Mobile(opts.adb,opts.port,opts.serial,True,'3.0.26'),opts.binary)
