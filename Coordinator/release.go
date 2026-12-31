//go:build ignore

// Run from Coordinator with: go run -buildvcs=false release.go
// A fixed Go toolchain and identical source bytes yield reproducible archives.
package main

import (
	"archive/tar"
	"archive/zip"
	"compress/gzip"
	"crypto/sha256"
	"fmt"
	"io"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"time"
)

func check(err error) {
	if err != nil {
		panic(err)
	}
}

func command(osName, arch string, args ...string) {
	cmd := exec.Command(filepath.Join(runtime.GOROOT(), "bin", "go"), args...)
	cmd.Stdout, cmd.Stderr = os.Stdout, os.Stderr
	cmd.Env = append(os.Environ(), "GOOS="+osName, "GOARCH="+arch, "GOAMD64=v1", "GOARM64=v8.0", "GOWORK=off", "CGO_ENABLED=0", "GOTOOLCHAIN=local", "GOPROXY=off", "GOFLAGS=", "GOEXPERIMENT=")
	check(cmd.Run())
}

func read(path string) []byte {
	p, err := os.ReadFile(path)
	check(err)
	return p
}

type entry struct {
	name string
	data []byte
	mode os.FileMode
}

func archive(target string, windows bool, files []entry) {
	file, err := os.Create(target)
	check(err)
	stamp := time.Date(2000, 1, 1, 0, 0, 0, 0, time.UTC)
	if windows {
		output := zip.NewWriter(file)
		for _, f := range files {
			header := &zip.FileHeader{Name: f.name, Method: zip.Deflate, Modified: stamp}
			header.SetMode(f.mode)
			w, err := output.CreateHeader(header)
			check(err)
			_, err = w.Write(f.data)
			check(err)
		}
		check(output.Close())
	} else {
		gz := gzip.NewWriter(file)
		output := tar.NewWriter(gz)
		for _, f := range files {
			header := &tar.Header{Name: f.name, Size: int64(len(f.data)), Mode: int64(f.mode), ModTime: stamp, Typeflag: tar.TypeReg, Format: tar.FormatUSTAR}
			check(output.WriteHeader(header))
			_, err := output.Write(f.data)
			check(err)
		}
		check(output.Close())
		check(gz.Close())
	}
	check(file.Close())
}

func main() {
	if !strings.HasPrefix(string(read("go.mod")), "module orbit-coordinator") {
		panic("Run from Coordinator")
	}
	command(runtime.GOOS, runtime.GOARCH, "test", "-count=1", "-buildvcs=false", "-mod=readonly", "./...")
	dir := filepath.Join("..", "artifacts", "coordinator-build")
	check(os.MkdirAll(dir, 0755))
	var sums strings.Builder
	for _, osName := range []string{"windows", "linux"} {
		for _, arch := range []string{"amd64", "arm64"} {
			windows := osName == "windows"
			platform := osName + "-" + map[string]string{"amd64": "x64", "arm64": "arm64"}[arch]
			exe, extension := "orbit-coordinator", ".tar.gz"
			if windows {
				exe, extension = "Orbit-Coordinator.exe", ".zip"
			}
			target := filepath.Join(dir, platform, exe)
			check(os.MkdirAll(filepath.Dir(target), 0755))
			command(osName, arch, "build", "-mod=readonly", "-trimpath", "-buildvcs=false", "-ldflags", "-s -w -buildid=", "-o", target, ".")
			files := []entry{{exe, read(target), 0755}, {"README.md", read("README.md"), 0644}, {"Caddyfile", read("Caddyfile"), 0644}, {"Go-LICENSE.txt", read(filepath.Join(runtime.GOROOT(), "LICENSE")), 0644}}
			if !windows {
				files = append(files, entry{"orbit-coordinator.service", read("orbit-coordinator.service"), 0644})
			}
			name := "Orbit-Coordinator-" + platform + extension
			out := filepath.Join(dir, name)
			archive(out, windows, files)
			hash := sha256.New()
			f, err := os.Open(out)
			check(err)
			_, err = io.Copy(hash, f)
			check(err)
			check(f.Close())
			fmt.Fprintf(&sums, "%x  %s\n", hash.Sum(nil), name)
		}
	}
	fmt.Print(sums.String())
	check(os.WriteFile(filepath.Join(dir, "Coordinator-SHA256SUMS.txt"), []byte(sums.String()), 0644))
}
