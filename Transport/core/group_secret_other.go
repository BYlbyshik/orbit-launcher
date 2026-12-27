//go:build !windows

package main

// Android's mesh.json is stored in the application's private files directory.
func groupSecret(data []byte, seal bool) []byte {
	return append([]byte(nil), data...)
}
