//go:build windows

package main

import (
	"context"
	"crypto/rand"
	"crypto/sha256"
	_ "embed"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"io"
	"net/netip"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"sync"
	"syscall"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"
)

//go:embed wintun.dll
var adapterDLL []byte

const adapterDigest = "e5da8447dc2c320edc0fc52fa01885c103de8c118481f683643cacc3220dafce"
const adapterSwitch = "--orbit-local-adapter"

var errAdapter = errors.New("Orbit: adapter unavailable")

// No user-supplied interface, routes, paths or executable arguments cross
// the privilege boundary. Group addresses have a separate, bounded encoding.
type adapterPair struct{ local, peer netip.Addr }

func decodeAdapterPair(b [2]byte) (adapterPair, error) {
	if b[1] > 3 {
		return decodeGroupAdapter(b)
	}
	if b[0] == 0 || b[0] == 255 || (b[1] != 1 && b[1] != 2) {
		return adapterPair{}, errAdapter
	}
	makeIP := func(last byte) netip.Addr { return netip.AddrFrom4([4]byte{10, 214, b[0], last}) }
	return adapterPair{makeIP(b[1]), makeIP(3 - b[1])}, nil
}

func encodeAdapterPair(local, peer string) ([2]byte, error) {
	a, err := netip.ParseAddr(local)
	if err != nil || !a.Is4() {
		return [2]byte{}, errAdapter
	}
	ip := a.As4()
	b := [2]byte{ip[2], ip[3]}
	if ip[1] == groupOctet {
		if ip[3] == 0 || ip[3] > groupMax || local != peer {
			return [2]byte{}, errAdapter
		}
		b[1] = ip[3] + 3
	} else if ip[1] != 214 || ip[3] > 2 {
		return [2]byte{}, errAdapter
	}
	pair, err := decodeAdapterPair(b)
	if err != nil || local != pair.local.String() || peer != pair.peer.String() {
		return [2]byte{}, errAdapter
	}
	return b, nil
}

func brokerRandom() string {
	var nonce [16]byte
	rand.Read(nonce[:])
	return hex.EncodeToString(nonce[:])
}
func brokerPipeName(id uint32, suffix string) (*uint16, error) {
	if id == 0 || len(suffix) != 32 {
		return nil, errAdapter
	}
	if _, err := hex.DecodeString(suffix); err != nil {
		return nil, errAdapter
	}
	return windows.UTF16PtrFromString("\\\\.\\pipe\\Orbit.Point." + strconv.FormatUint(uint64(id), 10) + "." + suffix)
}

func brokerSecurity(rules string) (*windows.SecurityAttributes, error) {
	descriptor, err := windows.SecurityDescriptorFromString("D:P" + rules)
	if err != nil {
		return nil, err
	}
	return &windows.SecurityAttributes{Length: uint32(unsafe.Sizeof(windows.SecurityAttributes{})), SecurityDescriptor: descriptor}, nil
}

func sameAdapterProcess(process windows.Handle, peer uint32) bool {
	if peer == 0 || peer == windows.GetCurrentProcessId() {
		return false
	}
	id, err := windows.GetProcessId(process)
	if err != nil || id != peer {
		return false
	}
	var selfSession, otherSession uint32
	if windows.ProcessIdToSessionId(windows.GetCurrentProcessId(), &selfSession) != nil ||
		windows.ProcessIdToSessionId(peer, &otherSession) != nil || selfSession != otherSession {
		return false
	}
	exe, err := os.Executable()
	if err != nil {
		return false
	}
	buf := make([]uint16, 32768)
	size := uint32(len(buf))
	if windows.QueryFullProcessImageName(process, 0, &buf[0], &size) != nil ||
		!strings.EqualFold(filepath.Clean(exe), filepath.Clean(windows.UTF16ToString(buf[:size]))) {
		return false
	}
	state, err := windows.WaitForSingleObject(process, 0)
	return err == nil && state == uint32(windows.WAIT_TIMEOUT)
}

// ShellExecuteExW with runas retains the exact process handle approved by
// Windows. Hiding the helper console never suppresses the system UAC prompt.
func launchAdapterBroker(nonce string) (windows.Handle, error) {
	exe, err := os.Executable()
	if err != nil {
		return 0, err
	}
	directory, err := windows.GetSystemDirectory()
	if err != nil {
		return 0, err
	}
	type shellInfo struct {
		Size, Mask                        uint32
		Window                            windows.Handle
		Verb, File, Parameters, Directory *uint16
		Show                              int32
		Instance                          windows.Handle
		IDList, Class, ClassKey           uintptr
		HotKey                            uint32
		Icon                              uintptr
		Process                           windows.Handle
	}
	args := adapterSwitch + " " + strconv.Itoa(os.Getpid()) + " " + nonce
	info := shellInfo{Mask: 0x40 | 0x100, Show: windows.SW_HIDE}
	info.Size = uint32(unsafe.Sizeof(info))
	info.Verb, _ = windows.UTF16PtrFromString("runas")
	info.File, _ = windows.UTF16PtrFromString(exe)
	info.Parameters, _ = windows.UTF16PtrFromString(args)
	info.Directory, _ = windows.UTF16PtrFromString(directory)
	runtime.LockOSThread()
	defer runtime.UnlockOSThread()
	if err = windows.CoInitializeEx(0, windows.COINIT_APARTMENTTHREADED|windows.COINIT_DISABLE_OLE1DDE); err != nil {
		return 0, err
	}
	defer windows.CoUninitialize()
	proc := windows.NewLazySystemDLL("shell32.dll").NewProc("ShellExecuteExW")
	ok, _, callErr := proc.Call(uintptr(unsafe.Pointer(&info)))
	if ok == 0 {
		return 0, callErr
	}
	if info.Process == 0 {
		return 0, errAdapter
	}
	return info.Process, nil
}

func waitAdapterClient(ctx context.Context, pipe, child windows.Handle) error {
	event, err := windows.CreateEvent(nil, 1, 0, nil)
	if err != nil {
		return err
	}
	defer windows.CloseHandle(event)
	ov := &windows.Overlapped{HEvent: event}
	err = windows.ConnectNamedPipe(pipe, ov)
	if err == nil || err == windows.ERROR_PIPE_CONNECTED {
		return nil
	}
	if err != windows.ERROR_IO_PENDING {
		return err
	}
	until := time.Now().Add(10 * time.Second)
	var n uint32
	for ctx.Err() == nil && time.Now().Before(until) {
		index, err := windows.WaitForMultipleObjects([]windows.Handle{event, child}, false, 150)
		if err != nil || index == windows.WAIT_OBJECT_0+1 {
			break
		}
		if index == windows.WAIT_OBJECT_0 {
			return windows.GetOverlappedResult(pipe, ov, &n, true)
		}
	}
	// Keep the event and OVERLAPPED alive until cancellation completes.
	windows.CancelIoEx(pipe, ov)
	windows.GetOverlappedResult(pipe, ov, &n, true)
	return errAdapter
}

// Only called by the local Start command after the two devices agreed.
func openAdapter(ctx context.Context, local, peer string) (io.ReadWriteCloser, error) {
	pair, err := encodeAdapterPair(local, peer)
	if err != nil {
		return nil, err
	}
	if err = ctx.Err(); err != nil {
		return nil, err
	}
	user, err := windows.GetCurrentProcessToken().GetTokenUser()
	if err != nil {
		return nil, err
	}
	sa, err := brokerSecurity("(A;;GA;;;BA)(A;;GA;;;" + user.User.Sid.String() + ")")
	if err != nil {
		return nil, err
	}
	nonce := brokerRandom()
	name, err := brokerPipeName(windows.GetCurrentProcessId(), nonce)
	if err != nil {
		return nil, err
	}
	pipe, err := windows.CreateNamedPipe(name, windows.PIPE_ACCESS_DUPLEX|windows.FILE_FLAG_FIRST_PIPE_INSTANCE|windows.FILE_FLAG_OVERLAPPED,
		windows.PIPE_TYPE_BYTE|windows.PIPE_REJECT_REMOTE_CLIENTS, 1, 65536, 65536, 0, sa)
	if err != nil {
		return nil, err
	}
	defer func() {
		if pipe != windows.InvalidHandle {
			windows.CloseHandle(pipe)
		}
	}()
	if err = ctx.Err(); err != nil {
		return nil, err
	}
	child, err := launchAdapterBroker(nonce)
	if err != nil {
		return nil, err
	}
	defer windows.CloseHandle(child)
	if err = ctx.Err(); err != nil {
		return nil, err
	}
	if err = waitAdapterClient(ctx, pipe, child); err != nil {
		return nil, err
	}
	var client uint32
	if windows.GetNamedPipeClientProcessId(pipe, &client) != nil || !sameAdapterProcess(child, client) {
		return nil, errAdapter
	}
	file := os.NewFile(uintptr(pipe), "orbit-adapter")
	pipe = windows.InvalidHandle
	conn := &adapterChannel{pipe: file}
	conn.stop = context.AfterFunc(ctx, func() { file.Close() })
	ok := false
	defer func() {
		if !ok {
			conn.Close()
		}
	}()
	if err = file.SetDeadline(time.Now().Add(45 * time.Second)); err != nil {
		return nil, err
	}
	if err = ctx.Err(); err != nil {
		return nil, err
	}
	if _, err = file.Write(pair[:]); err != nil {
		return nil, err
	}
	var answer [1]byte
	if _, err = io.ReadFull(file, answer[:]); err != nil || answer[0] != 1 || ctx.Err() != nil {
		return nil, errAdapter
	}
	if err = file.SetDeadline(time.Time{}); err != nil {
		return nil, err
	}
	ok = true
	return conn, nil
}

type adapterChannel struct {
	pipe *os.File
	stop func() bool
	once sync.Once
}

func (a *adapterChannel) Close() error {
	a.once.Do(func() { a.stop(); a.pipe.Close() })
	return nil
}
func (a *adapterChannel) Read(b []byte) (int, error)  { return readAdapterPacket(a.pipe, b) }
func (a *adapterChannel) Write(b []byte) (int, error) { return writeAdapterPacket(a.pipe, b) }

func readAdapterPacket(r io.Reader, b []byte) (int, error) {
	var header [2]byte
	if _, err := io.ReadFull(r, header[:]); err != nil {
		return 0, err
	}
	n := int(binary.BigEndian.Uint16(header[:]))
	if n < 20 || n > ipMTU {
		return 0, errAdapter
	}
	if n > len(b) {
		if _, err := io.CopyN(io.Discard, r, int64(n)); err != nil {
			return 0, err
		}
		return 0, io.ErrShortBuffer
	}
	return io.ReadFull(r, b[:n])
}
func writeAdapterPacket(w io.Writer, b []byte) (int, error) {
	if len(b) < 20 || len(b) > ipMTU {
		return 0, errAdapter
	}
	var frame [ipMTU + 2]byte
	binary.BigEndian.PutUint16(frame[:2], uint16(len(b)))
	n := copy(frame[2:], b)
	written, err := w.Write(frame[:n+2])
	if err != nil {
		return 0, err
	}
	if written != n+2 {
		return 0, io.ErrShortWrite
	}
	return n, nil
}

// Never fall through into the ordinary web host for malformed broker requests.
func handleAdapterArgs() bool {
	if len(os.Args) < 2 || os.Args[1] != adapterSwitch {
		return false
	}
	if len(os.Args) != 4 || !windows.GetCurrentProcessToken().IsElevated() {
		return true
	}
	pid, err := strconv.ParseUint(os.Args[2], 10, 32)
	if err != nil {
		return true
	}
	name, err := brokerPipeName(uint32(pid), os.Args[3])
	if err != nil {
		return true
	}
	parent, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION|windows.SYNCHRONIZE, false, uint32(pid))
	if err != nil {
		return true
	}
	defer windows.CloseHandle(parent)
	if !sameAdapterProcess(parent, uint32(pid)) {
		return true
	}
	// Identification only: the unprivileged pipe server cannot impersonate us.
	pipe, err := windows.CreateFile(name, windows.GENERIC_READ|windows.GENERIC_WRITE, 0, nil, windows.OPEN_EXISTING,
		windows.FILE_FLAG_OVERLAPPED|windows.SECURITY_SQOS_PRESENT|windows.SECURITY_IDENTIFICATION, 0)
	if err != nil {
		return true
	}
	var server uint32
	if windows.GetNamedPipeServerProcessId(pipe, &server) != nil || server != uint32(pid) || !sameAdapterProcess(parent, server) {
		windows.CloseHandle(pipe)
		return true
	}
	file := os.NewFile(uintptr(pipe), "orbit-adapter")
	defer file.Close()
	var pair [2]byte
	if file.SetReadDeadline(time.Now().Add(12*time.Second)) != nil {
		return true
	}
	if _, err := io.ReadFull(file, pair[:]); err != nil {
		return true
	}
	addresses, err := decodeAdapterPair(pair)
	if err != nil || file.SetReadDeadline(time.Time{}) != nil {
		return true
	}
	runAdapterBroker(file, addresses)
	return true
}

// Extract the embedded amd64 library exclusively in a fresh admin-only directory.
// Neither the caller's working directory nor its temporary directory is trusted.
func loadAdapterDLL() (windows.Handle, func(), error) {
	sum := sha256.Sum256(adapterDLL)
	if hex.EncodeToString(sum[:]) != adapterDigest {
		return 0, nil, errAdapter
	}
	root, err := windows.GetWindowsDirectory()
	if err != nil {
		return 0, nil, err
	}
	temp := filepath.Join(root, "Temp")
	parent, err := os.Lstat(temp)
	if err != nil || !parent.IsDir() || parent.Mode()&os.ModeSymlink != 0 {
		return 0, nil, errAdapter
	}
	directory := filepath.Join(temp, "Orbit-"+brokerRandom())
	name, err := windows.UTF16PtrFromString(directory)
	if err != nil {
		return 0, nil, err
	}
	sa, err := brokerSecurity("(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)")
	if err != nil {
		return 0, nil, err
	}
	if err = windows.CreateDirectory(name, sa); err != nil {
		return 0, nil, err
	}
	path := filepath.Join(directory, "wintun.dll")
	cleanup := func() { os.Remove(path); os.Remove(directory) }
	f, err := os.OpenFile(path, os.O_CREATE|os.O_WRONLY|os.O_EXCL, 0600)
	if err != nil {
		os.Remove(directory)
		return 0, nil, err
	}
	_, err = f.Write(adapterDLL)
	closeErr := f.Close()
	if err != nil || closeErr != nil {
		cleanup()
		return 0, nil, errAdapter
	}
	module, err := windows.LoadLibraryEx(path, 0, windows.LOAD_LIBRARY_SEARCH_SYSTEM32)
	if err != nil {
		cleanup()
		return 0, nil, err
	}
	return module, func() { windows.FreeLibrary(module); cleanup() }, nil
}

type windowsAdapter struct {
	index                                        uint32
	cleanup                                      func()
	handle, session                              uintptr
	ready                                        windows.Handle
	end, close, receive, release, allocate, send uintptr
}

func (d *windowsAdapter) Close() {
	if d.session != 0 {
		syscall.SyscallN(d.end, d.session)
	}
	if d.handle != 0 {
		syscall.SyscallN(d.close, d.handle)
	}
	d.cleanup()
}

func startWindowsAdapter(ctx context.Context, pair adapterPair) (*windowsAdapter, error) {
	if ctx.Err() != nil {
		return nil, ctx.Err()
	}
	module, cleanup, err := loadAdapterDLL()
	if err != nil {
		return nil, err
	}
	d := &windowsAdapter{cleanup: cleanup}
	ok := false
	defer func() {
		if !ok {
			d.Close()
		}
	}()
	var create, start, wait, luidOf uintptr
	for name, target := range map[string]*uintptr{
		"WintunCreateAdapter": &create, "WintunGetAdapterLUID": &luidOf, "WintunCloseAdapter": &d.close,
		"WintunStartSession": &start, "WintunGetReadWaitEvent": &wait, "WintunEndSession": &d.end,
		"WintunReceivePacket": &d.receive, "WintunReleaseReceivePacket": &d.release,
		"WintunAllocateSendPacket": &d.allocate, "WintunSendPacket": &d.send,
	} {
		if *target, err = windows.GetProcAddress(module, name); err != nil {
			return nil, err
		}
	}
	if ctx.Err() != nil {
		return nil, ctx.Err()
	}
	label, _ := windows.UTF16PtrFromString("Orbit " + brokerRandom()[:10])
	kind, _ := windows.UTF16PtrFromString("Orbit")
	d.handle, _, _ = syscall.SyscallN(create, uintptr(unsafe.Pointer(label)), uintptr(unsafe.Pointer(kind)), 0)
	if d.handle == 0 {
		return nil, errAdapter
	}
	d.session, _, _ = syscall.SyscallN(start, d.handle, 1<<20)
	if d.session == 0 {
		return nil, errAdapter
	}
	event, _, _ := syscall.SyscallN(wait, d.session)
	if event == 0 {
		return nil, errAdapter
	}
	d.ready = windows.Handle(event)
	var luid uint64
	syscall.SyscallN(luidOf, d.handle, uintptr(unsafe.Pointer(&luid)))
	var index uint32
	convert := windows.NewLazySystemDLL("iphlpapi.dll").NewProc("ConvertInterfaceLuidToIndex")
	status, _, _ := convert.Call(uintptr(unsafe.Pointer(&luid)), uintptr(unsafe.Pointer(&index)))
	if status != 0 || index == 0 {
		return nil, errAdapter
	}
	if err = configureAdapter(ctx, index, pair); err != nil {
		return nil, err
	}
	d.index = index
	ok = true
	return d, nil
}

func adapterCommands(index uint32, pair adapterPair) [][]string {
	id := strconv.FormatUint(uint64(index), 10)
	commands := [][]string{
		{"interface", "ipv4", "set", "subinterface", "interface=" + id, "mtu=" + strconv.Itoa(ipMTU), "store=active"},
		{"interface", "ipv4", "add", "address", "name=" + id, "address=" + pair.local.String(), "mask=255.255.255.255", "store=active"},
	}
	for _, peer := range adapterPeers(pair) {
		commands = append(commands, []string{"interface", "ipv4", "add", "route", "prefix=" + peer.String() + "/32", "interface=" + id, "store=active"})
	}
	return commands
}

func configureAdapter(ctx context.Context, index uint32, pair adapterPair) error {
	return runAdapterCommands(ctx, adapterCommands(index, pair))
}

func runAdapterCommands(ctx context.Context, commands [][]string) error {
	system, err := windows.GetSystemDirectory()
	if err != nil {
		return err
	}
	for _, args := range commands {
		if ctx.Err() != nil {
			return ctx.Err()
		}
		timeout, stop := context.WithTimeout(ctx, 7*time.Second)
		cmd := exec.CommandContext(timeout, filepath.Join(system, "netsh.exe"), args...)
		cmd.Dir = system
		cmd.Env = []string{"SystemRoot=" + filepath.Dir(system), "PATH=" + system}
		cmd.SysProcAttr = &syscall.SysProcAttr{CreationFlags: windows.CREATE_NO_WINDOW}
		err = cmd.Run()
		stop()
		if err != nil {
			return err
		}
	}
	return nil
}

// Packet memory belongs to Wintun and is valid only until release/send.
var adapterCopy = windows.NewLazySystemDLL("kernel32.dll").NewProc("RtlMoveMemory")

func (d *windowsAdapter) inject(packet []byte) bool {
	dst, _, err := syscall.SyscallN(d.allocate, d.session, uintptr(len(packet)))
	if dst == 0 {
		return err == windows.ERROR_BUFFER_OVERFLOW
	} // drop on congestion
	adapterCopy.Call(dst, uintptr(unsafe.Pointer(&packet[0])), uintptr(len(packet)))
	syscall.SyscallN(d.send, d.session, dst)
	return true
}

func (d *windowsAdapter) readPackets(ctx context.Context, pipe io.Writer, stop windows.Handle, pair adapterPair) {
	var packet [ipMTU]byte
	for ctx.Err() == nil {
		var size uint32
		src, _, err := syscall.SyscallN(d.receive, d.session, uintptr(unsafe.Pointer(&size)))
		if src == 0 {
			if err != windows.ERROR_NO_MORE_ITEMS {
				return
			}
			index, e := windows.WaitForMultipleObjects([]windows.Handle{stop, d.ready}, false, windows.INFINITE)
			if e != nil || index != windows.WAIT_OBJECT_0+1 {
				return
			}
			continue
		}
		valid := size >= 20 && size <= ipMTU
		if valid {
			adapterCopy.Call(uintptr(unsafe.Pointer(&packet[0])), src, uintptr(size))
		}
		syscall.SyscallN(d.release, d.session, src)
		if valid && adapterAllows(pair, packet[:size], true) {
			if _, err := writeAdapterPacket(pipe, packet[:size]); err != nil {
				return
			}
		}
	}
}

func runAdapterBroker(pipe *os.File, pair adapterPair) {
	stop, err := windows.CreateEvent(nil, 1, 0, nil)
	if err != nil {
		return
	}
	defer windows.CloseHandle(stop)
	ctx, cancel := context.WithCancel(context.Background())
	ready := make(chan *windowsAdapter, 1)
	finished := make(chan struct{})
	// Observe EOF during setup too. Parent termination or withdrawal cancels
	// pending configuration and releases the session and its temporary adapter.
	go func() {
		defer close(finished)
		defer windows.SetEvent(stop)
		defer cancel()
		defer pipe.Close()
		var device *windowsAdapter
		var packet [ipMTU]byte
		for {
			n, err := readAdapterPacket(pipe, packet[:])
			if err != nil {
				return
			}
			if device == nil {
				select {
				case device = <-ready:
				case <-ctx.Done():
					return
				}
			}
			if packet[0] == 0 {
				if !device.changeGroupRoute(ctx, pair, packet[:n]) {
					return
				}
				continue
			}
			if ctx.Err() != nil || !adapterAllows(pair, packet[:n], false) || !device.inject(packet[:n]) {
				return
			}
		}
	}()
	device, err := startWindowsAdapter(ctx, pair)
	defer func() {
		cancel()
		pipe.Close()
		<-finished
		if device != nil {
			device.Close()
		}
	}()
	if err != nil || ctx.Err() != nil {
		return
	}
	if _, err = pipe.Write([]byte{1}); err != nil {
		return
	}
	ready <- device
	device.readPackets(ctx, pipe, stop, pair)
}
