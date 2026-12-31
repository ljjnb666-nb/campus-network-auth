package startup

import (
	"bytes"
	"crypto/rand"
	"encoding/hex"
	"errors"
	"io"
	"os/exec"
	"sync"
	"time"
)

var ErrInvalidReceipt = errors.New("candidate startup receipt missing or invalid")
var ErrChangedBeforeCommit = errors.New("candidate changed before commit delivery")

// Receipt keeps a candidate suspended before interactive startup until the
// caller persists its installation decision. Losing the parent closes stdin.
type Receipt struct {
	input       io.WriteCloser
	done        chan struct{}
	result      error
	kill        func() error
	release     func()
	guard       func() error
	decision    sync.Once
	decisionErr error
}

func Start(executable, directory, version string, env []string, timeout time.Duration) (*Receipt, error) {
	return StartWithLease(executable, directory, version, env, timeout, func() error { return nil }, func() {})
}

func StartWithLease(executable, directory, version string, env []string, timeout time.Duration, guard func() error, release func()) (*Receipt, error) {
	transferred := false
	defer func() {
		if !transferred {
			release()
		}
	}()
	var random [32]byte
	if _, err := rand.Read(random[:]); err != nil {
		return nil, err
	}
	nonce := hex.EncodeToString(random[:])
	expected := []byte("health-v1 " + version + " " + nonce + "\n")
	cmd := exec.Command(executable, "--chezhi-update-health", nonce)
	cmd.Dir = directory
	cmd.Env = env
	input, err := cmd.StdinPipe()
	if err != nil {
		return nil, err
	}
	output, err := cmd.StdoutPipe()
	if err != nil {
		input.Close()
		return nil, err
	}
	if err = guard(); err == nil {
		err = cmd.Start()
	}
	if err != nil {
		input.Close()
		output.Close()
		return nil, err
	}

	read := make(chan bool, 1)
	go func() {
		actual := make([]byte, len(expected))
		_, err := io.ReadFull(output, actual)
		read <- err == nil && bytes.Equal(actual, expected)
	}()
	timer := time.NewTimer(timeout)
	defer timer.Stop()
	var healthy bool
	select {
	case healthy = <-read:
	case <-timer.C:
	}
	output.Close()
	receipt := &Receipt{input: input, done: make(chan struct{}), kill: cmd.Process.Kill, release: release, guard: guard}
	transferred = true
	go func() { receipt.result = cmd.Wait(); close(receipt.done) }()
	if !healthy {
		receipt.Abort()
		return nil, ErrInvalidReceipt
	}
	if err := guard(); err != nil {
		receipt.Abort()
		return nil, err
	}
	return receipt, nil
}

func (r *Receipt) Commit() error {
	r.decision.Do(func() {
		defer r.release()
		if err := r.guard(); err != nil {
			r.decisionErr = errors.Join(ErrChangedBeforeCommit, err)
			_ = r.input.Close()
			r.stop()
			return
		}
		_, err := io.WriteString(r.input, "commit\n")
		r.decisionErr = errors.Join(err, r.input.Close())
		if err != nil {
			r.stop()
		}
	})
	return r.decisionErr
}

func (r *Receipt) Abort() {
	r.decision.Do(func() {
		defer r.release()
		r.decisionErr = errors.New("candidate startup was aborted")
		_ = r.input.Close()
		r.stop()
	})
}

func (r *Receipt) stop() {
	select {
	case <-r.done:
	case <-time.After(3 * time.Second):
		_ = r.kill()
		<-r.done
	}
}

// Wait is used by the isolated fixture, which exits after acknowledgment.
func (r *Receipt) Wait(timeout time.Duration) error {
	select {
	case <-r.done:
		return r.result
	case <-time.After(timeout):
		return errors.New("candidate did not exit")
	}
}
