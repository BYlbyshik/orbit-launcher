package main

import (
	"encoding/json"
	"io"
	"os"
	"path/filepath"
	"strings"
	"syscall"
)

type pickerInput struct {
	Action, Session, ID, Path string
	Overwrite                 bool
}

// This entry point exists only on the private pipe from the WPF parent.
// Names received over the wire are never used as filesystem paths.
func (e *Engine) pickedFile(line []byte) {
	var p pickerInput
	if json.Unmarshal(line, &p) != nil || !filepath.IsAbs(p.Path) {
		return
	}
	target := filepath.Clean(p.Path)
	volume := filepath.VolumeName(target)
	if len(volume) != 2 || volume[1] != ':' || !filepath.IsLocal(strings.TrimLeft(target[2:], "/\\")) {
		return
	}
	if strings.ContainsAny(target[2:], ":\x00") {
		return
	}
	v := e.bulkInfo()
	if !v.Ready || p.Session != v.Session {
		return
	}
	switch p.Action {
	case "choose":
		if p.ID != "" {
			return
		}
		f, err := os.Open(target)
		if err != nil {
			e.pickError(v, false)
			return
		}
		info, err := f.Stat()
		if err != nil || !info.Mode().IsRegular() {
			f.Close()
			e.pickError(v, false)
			return
		}
		e.bulkChoose(p.Session, filepath.Base(target), info.Size(), f)
	case "accept":
		if v.Phase != "incoming" || v.ID != p.ID {
			return
		}
		old, err := os.Lstat(target)
		if err == nil && (!p.Overwrite || !old.Mode().IsRegular()) || err != nil && !os.IsNotExist(err) {
			e.pickError(v, true)
			return
		}
		tmp, err := os.CreateTemp(filepath.Dir(target), ".orbit-*.part")
		if err != nil {
			e.pickError(v, true)
			return
		}
		path := tmp.Name()
		e.bulkAccept(p.Session, p.ID, tmp, func(ok bool) error {
			if !ok {
				return os.Remove(path)
			}
			defer os.Remove(path)
			if old != nil {
				current, err := os.Lstat(target)
				if err != nil || !current.Mode().IsRegular() || !os.SameFile(old, current) ||
					current.Size() != old.Size() || !current.ModTime().Equal(old.ModTime()) {
					return io.ErrUnexpectedEOF
				}
				return os.Rename(path, target)
			}
			// Do not replace an unrelated file created after the save dialog.
			from, err := syscall.UTF16PtrFromString(path)
			if err != nil {
				return err
			}
			to, err := syscall.UTF16PtrFromString(target)
			if err != nil {
				return err
			}
			return syscall.MoveFile(from, to)
		})
	}
}
func (e *Engine) pickError(v BulkState, accept bool) {
	e.bulkAction(v.Session, false, func(b *bulkLink) bool {
		if b.view.ID != v.ID || b.view.Phase != v.Phase {
			return false
		}
		if accept {
			b.view.Error = "Не удалось создать файл. Выберите другое расположение."
		} else if b.active == nil {
			b.view.Error = "Не удалось открыть выбранный файл. Проверьте доступ."
		}
		return true
	})
}
