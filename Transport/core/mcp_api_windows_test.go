//go:build windows

package main

import (
	"bytes"
	"encoding/json"
	"io"
	"net/http"
	"net/url"
	"strings"
	"testing"
	"time"
)

// Real loopback HTTP on both ends, with the same simulated authenticated
// Transport pair as the network suite. No account data, VPN or cloud server.
type mcpTestLocal struct {
	url, key string
	client   *http.Client
}

func localCredentials(t *testing.T, g *groupService) mcpTestLocal {
	t.Helper()
	g.mu.Lock()
	defer g.mu.Unlock()
	if !g.action(groupRequest{Action: "mcp-api-on", Room: g.profile.Room}) {
		t.Fatal("API start")
	}
	v := g.view()
	g.mcpAPIToken(&v, "mcp-api-on")
	if !strings.HasPrefix(v.MCPEndpoint, "http://127.0.0.1:") || v.MCPToken != "" || bytes.Contains(pack(v), []byte(g.mcpAPI.token)) {
		t.Fatal("unexpected status/secret")
	}
	if !g.action(groupRequest{Action: "mcp-api-token", Room: g.profile.Room}) {
		t.Fatal("copy")
	}
	g.mcpAPIToken(&v, "mcp-api-token")
	if len(v.MCPToken) != 64 {
		t.Fatal("missing token")
	}
	next := g.view()
	g.mcpAPIToken(&next, "mcp-api-token")
	if next.MCPToken != "" {
		t.Fatal("stale token")
	}
	c := &http.Client{Timeout: 4 * time.Second, Transport: &http.Transport{DisableKeepAlives: true}}
	t.Cleanup(c.CloseIdleConnections)
	return mcpTestLocal{v.MCPEndpoint, v.MCPToken, c}
}

func (a mcpTestLocal) request(t *testing.T, status int, method string, params any, adjust func(*http.Request)) []byte {
	t.Helper()
	data := pack(map[string]any{"jsonrpc": "2.0", "id": 1, "method": method, "params": params})
	r, err := http.NewRequest("POST", a.url, bytes.NewReader(data))
	if err != nil {
		t.Fatal(err)
	}
	r.Header.Set("Accept", "application/json, text/event-stream")
	r.Header.Set("Content-Type", "application/json")
	r.Header.Set("Authorization", "Bearer "+a.key)
	r.Header.Set("MCP-Protocol-Version", "2025-11-25")
	if adjust != nil {
		adjust(r)
	}
	resp, err := a.client.Do(r)
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	body, err := io.ReadAll(resp.Body)
	if err != nil || resp.StatusCode != status || bytes.Contains(body, []byte(a.key)) {
		t.Fatalf("method %s status %d, wanted %d or response leaked a secret", method, resp.StatusCode, status)
	}
	return body
}

func (a mcpTestLocal) call(t *testing.T, name string, args any, expectedErr bool, out any) {
	t.Helper()
	raw := a.request(t, 200, "tools/call", map[string]any{"name": name, "arguments": args}, nil)
	var reply struct {
		Error  *struct{ Code int }
		Result struct {
			IsError           bool
			StructuredContent json.RawMessage
		}
	}
	if err := json.Unmarshal(raw, &reply); err != nil {
		t.Fatal(err)
	}
	if (reply.Error != nil || reply.Result.IsError) != expectedErr {
		t.Fatalf("unexpected tool result for %s: %.280s", name, raw)
	}
	if out != nil {
		if err := json.Unmarshal(reply.Result.StructuredContent, out); err != nil {
			t.Fatal(err)
		}
	}
}

func TestMCPAPIConsentAndIsolation(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	b, _ := newMockGroup(t, a, "B", 2)
	ab, ba := mockMeshPair(t, a, b)
	if meshAction(a, "mcp-api-on", "", "") || mcpSnapshot(a).MCPEndpoint != "" {
		t.Fatal("default")
	}
	if !meshAction(a, "mcp-on", "", "") || mcpSnapshot(a).MCPEndpoint != "" {
		t.Fatal("must not start API implicitly")
	}
	x := localCredentials(t, a)
	defer meshAction(a, "mcp-off", "", "")
	var empty struct{}
	for _, adjust := range []func(*http.Request){
		func(r *http.Request) { r.Header.Del("Authorization") },
		func(r *http.Request) { r.Header.Add("Authorization", "Bearer X") },
		func(r *http.Request) { r.Header.Set("Authorization", "Bearer invalid") },
	} {
		x.request(t, 401, "tools/list", empty, adjust)
	}
	for _, adjust := range []func(*http.Request){
		func(r *http.Request) { r.Host = "elsewhere.invalid" },
		func(r *http.Request) { r.Header.Set("Origin", "null") },
		func(r *http.Request) { r.Header.Set("Sec-Fetch-Site", "cross-site") },
		func(r *http.Request) { r.URL.RawQuery = url.Values{"x": {"y"}}.Encode() },
	} {
		x.request(t, 403, "tools/list", empty, adjust)
	}
	x.request(t, 405, "tools/list", empty, func(r *http.Request) { r.Method = "GET" })
	x.request(t, 413, "tools/list", strings.Repeat("x", mcpBodyLimit), nil)
	result := x.request(t, 200, "initialize", map[string]any{"protocolVersion": "2025-11-25", "capabilities": empty, "clientInfo": map[string]string{"name": "test", "version": "1"}}, nil)
	if !bytes.Contains(result, []byte("orbit-messenger")) {
		t.Fatal("initialize")
	}
	data := x.request(t, 200, "tools/list", empty, nil)
	var listed struct {
		Result struct{ Tools []struct{ Name string } }
	}
	if json.Unmarshal(data, &listed) != nil || len(listed.Result.Tools) != 3 {
		t.Fatal("wrong tools")
	}
	var peers mcpPeerList
	x.call(t, "orbit_mcp_peers", empty, false, &peers)
	if len(peers.Peers) != 0 {
		t.Fatal("unilateral visibility")
	}
	args := mcpSendInput{ab.remote.ID, "Delivered as text: /example"}
	x.call(t, "orbit_mcp_send", args, true, nil)
	if !meshAction(b, "mcp-on", "", "") {
		t.Fatal("second account")
	}
	awaitMCPPair(t, a, b, ab, ba, true)
	y := localCredentials(t, b)
	defer meshAction(b, "mcp-off", "", "")
	x.call(t, "orbit_mcp_peers", empty, false, &peers)
	if len(peers.Peers) != 1 || peers.Peers[0].PeerID != ab.remote.ID {
		t.Fatal("missing confirmed peer")
	}
	x.call(t, "orbit_mcp_send", mcpSendInput{"B", "alias only"}, true, nil)
	x.call(t, "orbit_mcp_send", mcpSendInput{ab.remote.ID, strings.Repeat("😀", 501)}, true, nil)
	var sent mcpQueued
	x.call(t, "orbit_mcp_send", args, false, &sent)
	if !sent.Queued {
		t.Fatal("queue")
	}
	eventually(t, "MCP received", func() bool { return len(mcpSnapshot(b).MCPEvents) == 1 })
	if len(mcpSnapshot(b).Messages) != 0 || len(mcpSnapshot(a).SentMessages) != 0 {
		t.Fatal("wrote to personal inbox")
	}
	if !mcpPost(b, ba, unique(16), "Ответ с телефона") {
		t.Fatal("native reply")
	}
	eventually(t, "MCP reply", func() bool { return len(mcpSnapshot(a).MCPEvents) == 2 })
	a.mu.Lock()
	a.messages = []groupText{{ID: unique(16), Peer: ab.remote.ID, Text: "personal"}}
	a.mu.Unlock()
	var page mcpPage
	x.call(t, "orbit_mcp_read", mcpReadInput{Limit: 1}, false, &page)
	if len(page.Messages) != 1 || !page.Messages[0].Self || page.Messages[0].ID != sent.ID {
		t.Fatal("first page")
	}
	x.call(t, "orbit_mcp_read", mcpReadInput{After: page.Cursor, PeerID: ab.remote.ID}, false, &page)
	if len(page.Messages) != 1 || page.Messages[0].Self || page.Messages[0].Text != "Ответ с телефона" {
		t.Fatal("inbox isolation")
	}
	y.call(t, "orbit_mcp_read", empty, false, &page)
	if len(page.Messages) != 2 || page.Messages[0].PeerID != ba.remote.ID || page.Messages[0].Text != args.Text {
		t.Fatal("MCP history")
	}
	x.call(t, "orbit_mcp_read", mcpReadInput{Limit: 65}, true, nil)
	a.mu.Lock()
	old := a.mcpAPI
	a.mu.Unlock()
	if !meshAction(a, "mcp-api-off", "", "") || mcpSnapshot(a).MCPEndpoint != "" || !mcpSnapshot(a).MCPEnabled {
		t.Fatal("separate off")
	}
	replacement := localCredentials(t, a)
	if replacement.key == x.key {
		t.Fatal("reused token")
	}
	replacement.request(t, 401, "tools/list", empty, func(r *http.Request) { r.Header.Set("Authorization", "Bearer "+x.key) })
	if _, _, err := old.send(t.Context(), nil, args); err == nil {
		t.Fatal("old session can send")
	}
	if !meshAction(a, "mcp-off", "", "") || mcpSnapshot(a).MCPEndpoint != "" || len(mcpSnapshot(a).MCPEvents) > 0 || len(mcpSnapshot(a).Messages) != 1 {
		t.Fatal("profile reset")
	}
	if resp, err := replacement.client.Get(replacement.url); err == nil {
		resp.Body.Close()
		t.Fatal("listener survived shutdown")
	}
}

func TestMCPMobileAPIToken(t *testing.T) {
	a, _ := newMockGroup(t, nil, "A", 1)
	m := &mobileGroup{service: a}
	defer meshAction(a, "mcp-off", "", "")
	for _, action := range []string{"mcp-on", "mcp-api-on", "mcp-api-token", "status", "mcp-api-off", "mcp-api-token"} {
		var v mobileGroupState
		body := string(pack(groupRequest{Room: a.profile.Room, Action: action}))
		if action == "status" {
			body = ""
		}
		if json.Unmarshal([]byte(m.command(a.folder, body, false)), &v) != nil {
			t.Fatal("bad mobile state")
		}
		if (v.MCPToken != "") != (v.MCPEndpoint != "" && action == "mcp-api-token") || (action == "mcp-api-on" && v.MCPEndpoint == "") {
			t.Fatal("mobile token isolation", action)
		}
	}
}
