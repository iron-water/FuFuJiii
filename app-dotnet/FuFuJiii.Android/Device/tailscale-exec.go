package main

import (
	"bufio"
	"context"
	"encoding/json"
	"fmt"
	"os"
	"time"

	_ "tailscale.com/feature/androidbin"
	"tailscale.com/tsnet"
	"tailscale.com/types/logger"
)

func main() {
	if len(os.Args) != 2 {
		return
	}

	input := bufio.NewScanner(os.Stdin)
	input.Buffer(make([]byte, 4096), 8192)
	if !input.Scan() {
		return
	}

	node := &tsnet.Server{
		Dir: os.Args[1], Hostname: "fufujiii-android", AuthKey: input.Text(),
		Logf: logger.Discard, UserLogf: logger.Discard,
	}
	output := json.NewEncoder(os.Stdout)
	// Only constant lifecycle markers may leave on stderr. Never log backend arguments or URLs.
	fmt.Fprintln(os.Stderr, "tsnet: starting")
	if err := node.Start(); err != nil {
		output.Encode(map[string]int{"code": 1})
		return
	}
	node.AuthKey = ""
	fmt.Fprintln(os.Stderr, "tsnet: ready")
	defer func() {
		if node != nil {
			node.Close()
		}
	}()
	if output.Encode(map[string]int{"code": 0}) != nil {
		return
	}

	loginPending := false
	for input.Scan() {
		var result any
		exit := false
		switch input.Text() {
		case "status":
			client, err := node.LocalClient()
			if err == nil {
				ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
				status, statusErr := client.Status(ctx)
				cancel()
				err = statusErr
				if status != nil && err == nil {
					needsLogin := status.BackendState == "NeedsLogin"
					if needsLogin && !loginPending {
						fmt.Fprintln(os.Stderr, "tsnet: login required")
					}
					loginPending = needsLogin
					data := map[string]any{"BackendState": status.BackendState, "TailscaleIPs": status.TailscaleIPs}
					if needsLogin {
						data["AuthURL"] = status.AuthURL
					}
					if status.Self != nil {
						data["Self"] = map[string]string{"DNSName": status.Self.DNSName}
					}
					result = data
				}
			}
			if err != nil || result == nil {
				result = map[string]int{"code": 2}
			}
		case "proxy":
			address, credential, _, err := node.Loopback()
			if err != nil {
				result = map[string]int{"code": 3}
			} else {
				result = map[string]string{"address": address, "credential": credential}
			}
		case "quit":
			code := 0
			if err := node.Close(); err != nil {
				code = 4
			}
			node = nil
			fmt.Fprintln(os.Stderr, "tsnet: closed")
			result = map[string]int{"code": code}
			exit = true
		default:
			result = map[string]int{"code": 5}
		}
		if output.Encode(result) != nil || exit {
			return
		}
	}
}
