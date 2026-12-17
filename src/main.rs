//! Arivi: the single application executable.

#![forbid(unsafe_code)]

mod app;
mod cli;
mod config;
mod gui;

fn main() {
    app::run();
}
