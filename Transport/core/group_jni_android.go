package main

/*
#include <jni.h>
static jsize orbitGroupLength(JNIEnv *env, jstring input) {
    return (*env)->GetStringLength(env,input);
}
static void orbitGroupCopy(JNIEnv *env,jstring input,jsize n,jchar *output) {
    (*env)->GetStringRegion(env,input,0,n,output);
}
static jstring orbitGroupString(JNIEnv *env,const jchar *input,jsize n) {
    return (*env)->NewString(env,input,n);
}
*/
import "C"

import (
	"encoding/base64"
	"os"
	"syscall"
	"unicode/utf16"
	"unsafe"
)

var androidGroup mobileGroup

// JSON may include astral characters, e.g. an emoji in a nickname. JNI's
// modified UTF-8 is not ordinary Go UTF-8. Copy UTF-16 directly at this boundary.
func groupInput(env *C.JNIEnv, value C.jstring, limit int) (string, bool) {
	if value == 0 {
		return "", false
	}
	n := C.orbitGroupLength(env, value)
	if n < 0 || int(n) > limit {
		return "", false
	}
	if n == 0 {
		return "", true
	}
	buf := make([]uint16, n)
	C.orbitGroupCopy(env, value, n, (*C.jchar)(unsafe.Pointer(&buf[0])))
	return string(utf16.Decode(buf)), true
}
func groupOutput(env *C.JNIEnv, value string) C.jstring {
	if value == "" {
		return jOut(env, "")
	}
	buf := utf16.Encode([]rune(value))
	return C.orbitGroupString(env, (*C.jchar)(unsafe.Pointer(&buf[0])), C.jsize(len(buf)))
}

//export Java_lab_orbit_net_Lab_groupPeerOpen
func Java_lab_orbit_net_Lab_groupPeerOpen(env *C.JNIEnv, cls C.jobject, path, peer C.jstring) C.jstring {
	folder, ok := groupInput(env, path, 4096)
	ticket, valid := groupInput(env, peer, 24)
	if !ok || !valid || !validGroupID(ticket) {
		return jOut(env, "")
	}
	return jOut(env, androidGroup.openPeer(folder, ticket))
}

//export Java_lab_orbit_net_Lab_groupPeerClose
func Java_lab_orbit_net_Lab_groupPeerClose(env *C.JNIEnv, cls C.jobject, peer C.jstring) {
	if ticket, ok := groupInput(env, peer, 24); ok && validGroupID(ticket) {
		androidGroup.closePeer(ticket)
	}
}

//export Java_lab_orbit_net_Lab_groupPeerBulkInfo
func Java_lab_orbit_net_Lab_groupPeerBulkInfo(env *C.JNIEnv, cls C.jobject, peer C.jstring) C.jstring {
	if ticket, ok := groupInput(env, peer, 24); ok && validGroupID(ticket) {
		if e := androidGroup.peerEngine(ticket, ""); e != nil {
			return jOut(env, base64.StdEncoding.EncodeToString(pack(e.bulkInfo())))
		}
	}
	return jOut(env, "")
}

//export Java_lab_orbit_net_Lab_groupOpen
func Java_lab_orbit_net_Lab_groupOpen(env *C.JNIEnv, cls C.jobject, path C.jstring) C.jstring {
	folder, ok := groupInput(env, path, 4096)
	if !ok {
		return jOut(env, "")
	}
	return groupOutput(env, androidGroup.command(folder, "", true))
}

//export Java_lab_orbit_net_Lab_groupCommand
func Java_lab_orbit_net_Lab_groupCommand(env *C.JNIEnv, cls C.jobject, path, input C.jstring) C.jstring {
	folder, ok := groupInput(env, path, 4096)
	if !ok {
		return jOut(env, "")
	}
	request, ok := groupInput(env, input, 32768)
	if !ok {
		return jOut(env, "")
	}
	return groupOutput(env, androidGroup.command(folder, request, false))
}

//export Java_lab_orbit_net_Lab_groupClose
func Java_lab_orbit_net_Lab_groupClose(env *C.JNIEnv, cls C.jobject, path C.jstring) {
	if folder, ok := groupInput(env, path, 4096); ok {
		androidGroup.close(folder)
	}
}

//export Java_lab_orbit_net_Lab_groupVpnStart
func Java_lab_orbit_net_Lab_groupVpnStart(env *C.JNIEnv, cls C.jobject, fd C.jint, token C.jstring) C.jboolean {
	if fd < 0 {
		return 0
	}
	session, ok := groupInput(env, token, 32)
	if !ok || len(session) != 32 || syscall.SetNonblock(int(fd), true) != nil {
		syscall.Close(int(fd))
		return 0
	}
	file := os.NewFile(uintptr(fd), "OrbitNetworkVPN")
	if file == nil {
		syscall.Close(int(fd))
		return 0
	}
	if androidGroup.startVPN(file, session) {
		return 1
	}
	return 0
}

//export Java_lab_orbit_net_Lab_groupVpnStop
func Java_lab_orbit_net_Lab_groupVpnStop(env *C.JNIEnv, cls C.jobject, token C.jstring) {
	if session, ok := groupInput(env, token, 32); ok {
		androidGroup.stopVPN(session)
	}
}
